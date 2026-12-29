using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SmartClipVault.Data;
using SmartClipVault.Models;
using SmartClipVault.Services;

// ── Minimal self-contained test runner ─────────────────────────────────────────

var tests = new List<(string Name, Action Run)>();

void Add(string name, Action run) => tests.Add((name, run));

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void AssertEqual<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{label}: expected '{expected}', got '{actual}'.");
}

static void AssertThrows<TEx>(Action act, string? messageFragment = null) where TEx : Exception
{
    try { act(); }
    catch (TEx ex)
    {
        if (messageFragment is not null
            && !ex.Message.Contains(messageFragment, StringComparison.OrdinalIgnoreCase))
            throw new Exception(
                $"Expected {typeof(TEx).Name} containing '{messageFragment}', got: {ex.Message}");
        return;
    }
    throw new Exception($"Expected {typeof(TEx).Name} but no exception was thrown.");
}

// ─── ParseVersion ──────────────────────────────────────────────────────────────

Add("ParseVersion_SimpleSemVer", () =>
{
    var (maj, min, pat) = UpdateService.ParseVersion("1.2.3");
    AssertEqual(1, maj, "major"); AssertEqual(2, min, "minor"); AssertEqual(3, pat, "patch");
});

Add("ParseVersion_WithVPrefix", () =>
{
    var (maj, min, pat) = UpdateService.ParseVersion("v2.10.0");
    AssertEqual(2, maj, "major"); AssertEqual(10, min, "minor"); AssertEqual(0, pat, "patch");
});

Add("ParseVersion_StripsPrereleaseTag", () =>
{
    var (maj, min, pat) = UpdateService.ParseVersion("1.3.0-rc1");
    AssertEqual(1, maj, "major"); AssertEqual(3, min, "minor"); AssertEqual(0, pat, "patch");
});

Add("ParseVersion_InvalidThrows", () =>
    AssertThrows<FormatException>(() => UpdateService.ParseVersion("not-a-version")));

Add("ParseVersion_EmptyThrows", () =>
    AssertThrows<ArgumentException>(() => UpdateService.ParseVersion("")));

// ─── IsNewer ───────────────────────────────────────────────────────────────────

Add("IsNewer_MajorBump", () =>
    Assert(UpdateService.IsNewer("1.0.0", "2.0.0"), "2.0.0 should be newer than 1.0.0"));

Add("IsNewer_MinorBump", () =>
    Assert(UpdateService.IsNewer("1.0.0", "1.1.0"), "1.1.0 should be newer than 1.0.0"));

Add("IsNewer_PatchBump", () =>
    Assert(UpdateService.IsNewer("1.0.0", "1.0.1"), "1.0.1 should be newer than 1.0.0"));

Add("IsNewer_SameVersion", () =>
    Assert(!UpdateService.IsNewer("1.2.3", "1.2.3"), "same version should not be newer"));

Add("IsNewer_OlderLatest", () =>
    Assert(!UpdateService.IsNewer("2.0.0", "1.9.9"), "1.9.9 should not be newer than 2.0.0"));

Add("IsNewer_MajorOverridesMinor", () =>
    Assert(!UpdateService.IsNewer("2.0.0", "1.99.99"), "1.99.99 should not be newer than 2.0.0"));

// ─── ParseRelease ──────────────────────────────────────────────────────────────

static string MakeReleaseJson(
    string tag = "v1.2.3",
    bool draft = false,
    bool prerelease = false,
    string? zipName = null,
    string? zipUrl = null,
    bool includeSha256 = true)
{
    var version = tag.TrimStart('v');
    var resolvedZipName = zipName ?? $"SmartClipVault-v{version}-win-x64.zip";
    var resolvedZipUrl  = zipUrl  ?? $"{UpdateService.AllowedAssetPrefix}{tag}/{resolvedZipName}";
    var sha256Url = $"{UpdateService.AllowedAssetPrefix}{tag}/SHA256SUMS.txt";

    var assets = new StringBuilder();
    assets.Append($"{{\"name\":\"{resolvedZipName}\",\"browser_download_url\":\"{resolvedZipUrl}\"}}");
    if (includeSha256)
        assets.Append($",{{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"{sha256Url}\"}}");

    return $$"""
        {
          "tag_name": "{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": [{{assets}}]
        }
        """;
}

Add("ParseRelease_ValidRelease", () =>
{
    var json = MakeReleaseJson();
    var info = UpdateService.ParseRelease(json);
    Assert(info is not null, "should parse valid release");
    AssertEqual("1.2.3", info!.Version, "version");
    Assert(info.ZipUrl.StartsWith(UpdateService.AllowedAssetPrefix, StringComparison.Ordinal), "zip URL prefix");
    Assert(info.Sha256Url.Contains("SHA256SUMS.txt", StringComparison.Ordinal), "sha256 URL");
});

Add("ParseRelease_Draft_ReturnsNull", () =>
{
    var info = UpdateService.ParseRelease(MakeReleaseJson(draft: true));
    Assert(info is null, "draft release should return null");
});

Add("ParseRelease_Prerelease_ReturnsNull", () =>
{
    var info = UpdateService.ParseRelease(MakeReleaseJson(prerelease: true));
    Assert(info is null, "prerelease should return null");
});

Add("ParseRelease_MissingZipAsset_ReturnsNull", () =>
{
    var info = UpdateService.ParseRelease(MakeReleaseJson(zipName: "WrongName.zip"));
    Assert(info is null, "missing zip asset should return null");
});

Add("ParseRelease_MissingSha256Asset_ReturnsNull", () =>
{
    var info = UpdateService.ParseRelease(MakeReleaseJson(includeSha256: false));
    Assert(info is null, "missing SHA256SUMS.txt should return null");
});

Add("ParseRelease_DisallowedUrl_ReturnsNull", () =>
{
    UpdateService.AllowLocalUrls = false;
    var json = MakeReleaseJson(zipUrl: "https://evil.example.com/evil.zip");
    var info = UpdateService.ParseRelease(json);
    Assert(info is null, "disallowed URL should return null");
});

Add("ParseRelease_LocalhostAllowedInTestMode", () =>
{
    UpdateService.AllowLocalUrls = true;
    try
    {
        var json = $$"""
            {
              "tag_name": "v9.9.9",
              "draft": false,
              "prerelease": false,
              "assets": [
                {"name":"SmartClipVault-v9.9.9-win-x64.zip","browser_download_url":"http://127.0.0.1:8080/SmartClipVault-v9.9.9-win-x64.zip"},
                {"name":"SHA256SUMS.txt","browser_download_url":"http://localhost:8080/SHA256SUMS.txt"}
              ]
            }
            """;
        var info = UpdateService.ParseRelease(json);
        Assert(info is not null, "localhost URL should be allowed in test mode");
        AssertEqual("9.9.9", info!.Version, "version");
    }
    finally
    {
        UpdateService.AllowLocalUrls = false;
    }
});

// ─── ParseSha256 ───────────────────────────────────────────────────────────────

Add("ParseSha256_TwoSpaceSeparator", () =>
{
    var hash = new string('a', 64);
    var text = $"{hash}  SmartClipVault-v1.0.0-win-x64.zip";
    var result = UpdateService.ParseSha256(text, "SmartClipVault-v1.0.0-win-x64.zip");
    AssertEqual(hash, result, "hash");
});

Add("ParseSha256_AsteriskSeparator", () =>
{
    var hash = new string('b', 64);
    var text = $"{hash} *SmartClipVault-v1.0.0-win-x64.zip";
    var result = UpdateService.ParseSha256(text, "SmartClipVault-v1.0.0-win-x64.zip");
    AssertEqual(hash, result, "hash");
});

Add("ParseSha256_CrlfLineEndings", () =>
{
    var hash = new string('c', 64);
    var text = $"irrelevant  other.zip\r\n{hash}  target.zip\r\n";
    var result = UpdateService.ParseSha256(text, "target.zip");
    AssertEqual(hash, result, "hash");
});

Add("ParseSha256_CaseInsensitiveFilename", () =>
{
    var hash = new string('d', 64);
    var text = $"{hash}  MyFile.ZIP";
    var result = UpdateService.ParseSha256(text, "myfile.zip");
    AssertEqual(hash, result, "hash");
});

Add("ParseSha256_UppercaseHashNormalized", () =>
{
    var hash = new string('A', 64);
    var text = $"{hash}  asset.zip";
    var result = UpdateService.ParseSha256(text, "asset.zip");
    AssertEqual(hash.ToLowerInvariant(), result, "hash should be lowercased");
});

Add("ParseSha256_NotFound_ReturnsNull", () =>
{
    var text = $"{new string('e', 64)}  other.zip";
    var result = UpdateService.ParseSha256(text, "missing.zip");
    Assert(result is null, "should return null when not found");
});

// ─── ExtractExe ────────────────────────────────────────────────────────────────

static string MakeTempDir() =>
    Directory.CreateTempSubdirectory("SelfTest_").FullName;

static string CreateZip(string dir, params (string entryName, byte[] content)[] entries)
{
    var zipPath = Path.Combine(dir, $"test_{Guid.NewGuid():N}.zip");
    using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
    foreach (var (name, content) in entries)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(content);
    }
    return zipPath;
}

static byte[] FakeExe() => [0x4D, 0x5A]; // MZ header

Add("ExtractExe_ValidZip_ReturnsExePath", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var zipPath = CreateZip(tmp, ("SmartClipVault.exe", FakeExe()));
        var dest = Path.Combine(tmp, "out");
        var result = UpdateService.ExtractExe(zipPath, dest);
        Assert(File.Exists(result), "extracted exe should exist");
        Assert(result.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), "result should be .exe path");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("ExtractExe_NoExeInZip_Throws", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var zipPath = CreateZip(tmp, ("readme.txt", Encoding.UTF8.GetBytes("hello")));
        var dest = Path.Combine(tmp, "out");
        AssertThrows<InvalidOperationException>(
            () => UpdateService.ExtractExe(zipPath, dest),
            "No .exe file found");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("ExtractExe_ZipSlip_DotDot_Throws", () =>
{
    var tmp = MakeTempDir();
    try
    {
        // ZipArchive.CreateEntry stores the name as-is; reading it back yields "../outside.exe"
        var zipPath = CreateZip(tmp, ("../outside.exe", FakeExe()));
        var dest = Path.Combine(tmp, "out");
        AssertThrows<InvalidOperationException>(
            () => UpdateService.ExtractExe(zipPath, dest),
            "Zip-Slip");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("ExtractExe_ZipSlip_AbsolutePath_Throws", () =>
{
    // Drive-letter path like "C:\evil.exe" contains ':' which is rejected.
    var tmp = MakeTempDir();
    try
    {
        var zipPath = CreateZip(tmp, ("C:\\evil.exe", FakeExe()));
        var dest = Path.Combine(tmp, "out");
        AssertThrows<InvalidOperationException>(
            () => UpdateService.ExtractExe(zipPath, dest),
            "Unsafe entry path");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("ExtractExe_OversizedEntry_Throws", () =>
{
    // Write a zip entry that declares 101 MB uncompressed size by crafting raw zip bytes.
    // We use a trick: create a valid zip with a small compressed payload that declares
    // a very large uncompressed length in the local file header to simulate a zip bomb.
    var tmp = MakeTempDir();
    try
    {
        var zipPath = Path.Combine(tmp, "bomb.zip");
        WriteFakeOversizedZip(zipPath);
        var dest = Path.Combine(tmp, "out");
        AssertThrows<InvalidOperationException>(
            () => UpdateService.ExtractExe(zipPath, dest),
            "512 MB");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

static void WriteFakeOversizedZip(string path)
{
    // Build a syntactically valid ZIP with one entry "bomb.exe" whose uncompressed size
    // is reported as 101 MB in the central directory and local file header.
    // The actual payload is just 2 bytes, stored (method 0 = STORED).
    // ZipFile.OpenRead reads the central directory; entry.Length comes from that record.
    const long fakeSize = 513L * 1024 * 1024; // > 512 MB limit
    var fileName = Encoding.ASCII.GetBytes("bomb.exe");
    var data = new byte[] { 0x4D, 0x5A };

    using var ms = new MemoryStream();
    using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

    // Local file header
    uint localHeaderOffset = 0;
    bw.Write(0x04034b50u);    // signature
    bw.Write((ushort)20);     // version needed
    bw.Write((ushort)0);      // flags
    bw.Write((ushort)0);      // compression: STORED
    bw.Write((ushort)0);      // mod time
    bw.Write((ushort)0);      // mod date
    bw.Write(0u);             // CRC-32 (irrelevant — won't be opened)
    bw.Write((uint)data.Length); // compressed size
    bw.Write((uint)fakeSize); // uncompressed size (FAKE — 101 MB)
    bw.Write((ushort)fileName.Length);
    bw.Write((ushort)0);      // extra len
    bw.Write(fileName);
    bw.Write(data);

    // Central directory record
    uint cdOffset = (uint)ms.Position;
    bw.Write(0x02014b50u);    // signature
    bw.Write((ushort)20);     // version made by
    bw.Write((ushort)20);     // version needed
    bw.Write((ushort)0);      // flags
    bw.Write((ushort)0);      // compression
    bw.Write((ushort)0);      // mod time
    bw.Write((ushort)0);      // mod date
    bw.Write(0u);             // CRC-32
    bw.Write((uint)data.Length); // compressed size
    bw.Write((uint)fakeSize); // uncompressed size (FAKE)
    bw.Write((ushort)fileName.Length);
    bw.Write((ushort)0);      // extra len
    bw.Write((ushort)0);      // comment len
    bw.Write((ushort)0);      // disk start
    bw.Write((ushort)0);      // internal attrs
    bw.Write(0u);             // external attrs
    bw.Write(localHeaderOffset);
    bw.Write(fileName);

    // End of central directory record
    uint cdSize = (uint)(ms.Position - cdOffset);
    bw.Write(0x06054b50u);    // signature
    bw.Write((ushort)0);      // disk
    bw.Write((ushort)0);      // disk with CD
    bw.Write((ushort)1);      // entries on this disk
    bw.Write((ushort)1);      // total entries
    bw.Write(cdSize);
    bw.Write(cdOffset);
    bw.Write((ushort)0);      // comment len

    File.WriteAllBytes(path, ms.ToArray());
}

// ─── Verify SHA-256 round-trip ─────────────────────────────────────────────────

Add("VerifySha256_CorrectHash_ReturnsTrue", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var filePath = Path.Combine(tmp, "data.bin");
        var content = Encoding.UTF8.GetBytes("hello SmartClipVault");
        File.WriteAllBytes(filePath, content);
        var expected = Convert.ToHexString(SHA256.HashData(content));
        Assert(UpdateService.VerifySha256(filePath, expected), "correct hash should verify");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("VerifySha256_WrongHash_ReturnsFalse", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var filePath = Path.Combine(tmp, "data.bin");
        File.WriteAllBytes(filePath, [0x01]);
        Assert(!UpdateService.VerifySha256(filePath, new string('0', 64)), "wrong hash should fail");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

// ─── SSRF, Redirect Validation, Real Zip-Bomb, & ApplyStagedUpdate ─────────────

Add("ParseRelease_PathTraversalInUrl_ReturnsNull", () =>
{
    UpdateService.AllowLocalUrls = false;
    var json = MakeReleaseJson(
        zipUrl: $"{UpdateService.AllowedAssetPrefix}../../otheruser/otherrepo/releases/download/v1.2.3/SmartClipVault-v1.2.3-win-x64.zip");
    var info = UpdateService.ParseRelease(json);
    Assert(info is null, "URL with .. traversal should be rejected");
});

Add("ParseRelease_LocalhostSpoofDomain_ReturnsNull", () =>
{
    UpdateService.AllowLocalUrls = true;
    try
    {
        var json = MakeReleaseJson(zipUrl: "http://localhost.evil.com/SmartClipVault-v1.2.3-win-x64.zip");
        var info = UpdateService.ParseRelease(json);
        Assert(info is null, "spoofed localhost domain should be rejected");
    }
    finally
    {
        UpdateService.AllowLocalUrls = false;
    }
});

Add("CheckForUpdateAsync_BlocksUnsafeRedirect_WithLocalServer", () =>
{
    UpdateService.AllowLocalUrls = true;
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    var serverTask = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buf = new byte[1024];
        _ = await stream.ReadAsync(buf);
        var resp = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest/meta-data/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(resp);
    });

    try
    {
        AssertThrows<InvalidOperationException>(() =>
            UpdateService.CheckForUpdateAsync(
                "1.0.0",
                releasesApiUrl: $"http://127.0.0.1:{port}/latest").GetAwaiter().GetResult(),
            "Blocked unsafe HTTP redirect");
        serverTask.GetAwaiter().GetResult();
    }
    finally
    {
        UpdateService.AllowLocalUrls = false;
    }
});

Add("DownloadAndStageUpdateAsync_BlocksUnsafeRedirect_WithLocalServer", () =>
{
    UpdateService.AllowLocalUrls = true;
    var tmp = MakeTempDir();
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    var serverTask = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buf = new byte[1024];
        _ = await stream.ReadAsync(buf);
        var resp = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\nLocation: https://evil.example.com/payload.zip\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(resp);
    });

    try
    {
        var info = new UpdateService.ReleaseInfo(
            "1.2.3",
            $"http://127.0.0.1:{port}/SmartClipVault-v1.2.3-win-x64.zip",
            $"http://127.0.0.1:{port}/SHA256SUMS.txt");

        AssertThrows<InvalidOperationException>(() =>
            UpdateService.DownloadAndStageUpdateAsync(info, tmp).GetAwaiter().GetResult(),
            "Blocked unsafe HTTP redirect");
        serverTask.GetAwaiter().GetResult();
    }
    finally
    {
        UpdateService.AllowLocalUrls = false;
        Directory.Delete(tmp, recursive: true);
    }
});

Add("DownloadAndStageUpdateAsync_AllowsGitHubCdnRedirect_AndBlocksDowngrade", () =>
{
    UpdateService.AllowLocalUrls = false;
    var tmp = MakeTempDir();
    try
    {
        var zipBuildDir = MakeTempDir();
        try
        {
            var sourceZip = CreateZip(zipBuildDir, ("SmartClipVault.exe", FakeExe()));
            var zipBytes = File.ReadAllBytes(sourceZip);
            var zipHash = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            var sumsText = $"{zipHash}  SmartClipVault-v1.2.3-win-x64.zip\n";

            var zipUrl = $"{UpdateService.AllowedAssetPrefix}v1.2.3/SmartClipVault-v1.2.3-win-x64.zip";
            var shaUrl = $"{UpdateService.AllowedAssetPrefix}v1.2.3/SHA256SUMS.txt";
            var cdnUrl = "https://objects.githubusercontent.com/github-production-release-asset/test.zip";

            using var handler = new StubHttpMessageHandler(req =>
            {
                var u = req.RequestUri!.AbsoluteUri;
                if (u == zipUrl)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri(cdnUrl);
                    return redirect;
                }
                if (u == cdnUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                if (u == shaUrl)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsText) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var client = new HttpClient(handler);

            var info = new UpdateService.ReleaseInfo("1.2.3", zipUrl, shaUrl);
            var stagedExe = UpdateService.DownloadAndStageUpdateAsync(info, tmp, client).GetAwaiter().GetResult();
            Assert(File.Exists(stagedExe), "staged exe should exist after allowed GitHub CDN redirect");
            Assert(!File.Exists(Path.Combine(tmp, "SmartClipVault-v1.2.3-win-x64.zip")),
                "downloaded zip should be cleaned up after staging");

            // Also verify HTTP downgrade redirect from HTTPS GitHub asset URL is blocked.
            using var downgradeHandler = new StubHttpMessageHandler(_ =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://objects.githubusercontent.com/downgrade.zip");
                return redirect;
            });
            using var downgradeClient = new HttpClient(downgradeHandler);
            AssertThrows<InvalidOperationException>(() =>
                UpdateService.DownloadAndStageUpdateAsync(info, tmp, downgradeClient).GetAwaiter().GetResult(),
                "Blocked unsafe HTTP redirect");
        }
        finally
        {
            Directory.Delete(zipBuildDir, recursive: true);
        }
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
});

Add("ExtractExe_PartialFailure_CleansUpExtractedFilesAndDirs", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var zipPath = Path.Combine(tmp, "partial_fail.zip");
        WriteCorruptSecondEntryZip(zipPath);
        var dest = Path.Combine(tmp, "out");
        Directory.CreateDirectory(dest);

        AssertThrows<InvalidDataException>(() => UpdateService.ExtractExe(zipPath, dest));

        var remainingFiles = Directory.GetFiles(dest, "*", SearchOption.AllDirectories);
        var remainingDirs = Directory.GetDirectories(dest, "*", SearchOption.AllDirectories);
        AssertEqual(0, remainingFiles.Length, "no partial extracted files should remain after failure");
        AssertEqual(0, remainingDirs.Length, "no newly created subdirectories should remain after failure");
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
});

Add("CopyStreamWithLimit_Exceeds100MB_Throws", () =>
{
    const int totalBombBytes = 101 * 1024 * 1024;
    using var cms = new MemoryStream();
    using (var ds = new DeflateStream(cms, CompressionLevel.Fastest, leaveOpen: true))
    {
        var zeroChunk = new byte[1024 * 1024];
        for (var i = 0; i < totalBombBytes / zeroChunk.Length; i++)
            ds.Write(zeroChunk, 0, zeroChunk.Length);
    }
    cms.Position = 0;

    using var decompressor = new DeflateStream(cms, CompressionMode.Decompress);
    long actualTotal = 0;
    AssertThrows<InvalidOperationException>(
        () => UpdateService.CopyStreamWithLimit(decompressor, Stream.Null, 100L * 1024 * 1024, ref actualTotal),
        "100 MB");
});

static void WriteCorruptSecondEntryZip(string path)
{
    var helperName = Encoding.ASCII.GetBytes("sub/helper.exe");
    var helperData = new byte[] { 0x4D, 0x5A };
    var corruptName = Encoding.ASCII.GetBytes("corrupt.exe");
    var corruptPayload = new byte[] { 0xFF, 0xFF, 0x00, 0x01 };

    using var ms = new MemoryStream();
    using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

    uint lfh1Offset = (uint)ms.Position;
    bw.Write(0x04034b50u);
    bw.Write((ushort)20);
    bw.Write((ushort)0);
    bw.Write((ushort)0); // STORED
    bw.Write((ushort)0);
    bw.Write((ushort)0);
    bw.Write(0u);
    bw.Write((uint)helperData.Length);
    bw.Write((uint)helperData.Length);
    bw.Write((ushort)helperName.Length);
    bw.Write((ushort)0);
    bw.Write(helperName);
    bw.Write(helperData);

    uint lfh2Offset = (uint)ms.Position;
    bw.Write(0x04034b50u);
    bw.Write((ushort)20);
    bw.Write((ushort)0);
    bw.Write((ushort)8); // DEFLATE (invalid stream triggers InvalidDataException on read)
    bw.Write((ushort)0);
    bw.Write((ushort)0);
    bw.Write(0u);
    bw.Write((uint)corruptPayload.Length);
    bw.Write(100u);
    bw.Write((ushort)corruptName.Length);
    bw.Write((ushort)0);
    bw.Write(corruptName);
    bw.Write(corruptPayload);

    uint cdOffset = (uint)ms.Position;

    void WriteCdEntry(byte[] name, ushort method, uint compSize, uint uncompSize, uint lfhOffset)
    {
        bw.Write(0x02014b50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write(method);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(compSize);
        bw.Write(uncompSize);
        bw.Write((ushort)name.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(lfhOffset);
        bw.Write(name);
    }

    WriteCdEntry(helperName, 0, (uint)helperData.Length, (uint)helperData.Length, lfh1Offset);
    WriteCdEntry(corruptName, 8, (uint)corruptPayload.Length, 100u, lfh2Offset);

    uint cdSize = (uint)(ms.Position - cdOffset);
    bw.Write(0x06054b50u);
    bw.Write((ushort)0);
    bw.Write((ushort)0);
    bw.Write((ushort)2);
    bw.Write((ushort)2);
    bw.Write(cdSize);
    bw.Write(cdOffset);
    bw.Write((ushort)0);

    File.WriteAllBytes(path, ms.ToArray());
}

Add("ApplyStagedUpdateCore_UsesUseShellExecuteFalseAndReplacesExe", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var currentExe = Path.Combine(tmp, "SmartClipVault.exe");
        var stagedExe = Path.Combine(tmp, "staged.exe");
        File.WriteAllBytes(currentExe, [0x01, 0x02]);
        File.WriteAllBytes(stagedExe, [0x03, 0x04]);

        ProcessStartInfo? capturedPsi = null;
        var shutdownCalled = false;

        UpdateService.ApplyStagedUpdateCore(
            stagedExe,
            currentExe,
            psi =>
            {
                capturedPsi = psi;
                return new Process();
            },
            () => shutdownCalled = true);

        Assert(capturedPsi is not null, "processStarter should have been called");
        Assert(!capturedPsi!.UseShellExecute, "UseShellExecute must be false");
        AssertEqual(currentExe, capturedPsi.FileName, "FileName");
        AssertEqual(tmp, capturedPsi.WorkingDirectory, "WorkingDirectory");
        AssertEqual(0, capturedPsi.ArgumentList.Count, "ArgumentList");
        Assert(string.IsNullOrEmpty(capturedPsi.Arguments), "Arguments should be empty");
        Assert(shutdownCalled, "shutdownAction should be invoked");
        Assert(File.Exists(currentExe + ".old"), ".old backup should exist");
        Assert(File.ReadAllBytes(currentExe).AsSpan().SequenceEqual(new byte[] { 0x03, 0x04 }), "currentExe should hold new bytes");
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
});

Add("ApplyStagedUpdateCore_WhenProcessStartFails_RollsBack", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var currentExe = Path.Combine(tmp, "SmartClipVault.exe");
        var stagedExe = Path.Combine(tmp, "staged.exe");
        File.WriteAllBytes(currentExe, [0xAA, 0xBB]);
        File.WriteAllBytes(stagedExe, [0xCC, 0xDD]);

        var shutdownCalled = false;
        AssertThrows<InvalidOperationException>(() =>
            UpdateService.ApplyStagedUpdateCore(
                stagedExe,
                currentExe,
                _ => throw new InvalidOperationException("launch failed"),
                () => shutdownCalled = true),
            "launch failed");

        Assert(!shutdownCalled, "shutdown should not run on failure");
        Assert(File.ReadAllBytes(currentExe).AsSpan().SequenceEqual(new byte[] { 0xAA, 0xBB }), "currentExe should roll back to original bytes");
        Assert(!File.Exists(currentExe + ".old"), ".old should be moved back during rollback");
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
});

Add("ApplyStagedUpdateCore_WhenOldExeLocked_UsesUniqueBackupAndSucceeds", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var currentExe = Path.Combine(tmp, "SmartClipVault.exe");
        var oldExe = currentExe + ".old";
        var stagedExe = Path.Combine(tmp, "staged.exe");
        File.WriteAllBytes(currentExe, [0x11]);
        File.WriteAllBytes(oldExe, [0x00]);
        File.WriteAllBytes(stagedExe, [0x22]);

        using (new FileStream(oldExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            UpdateService.ApplyStagedUpdateCore(
                stagedExe,
                currentExe,
                _ => new Process(),
                () => { });
        }

        Assert(File.ReadAllBytes(currentExe).AsSpan().SequenceEqual(new byte[] { 0x22 }), "currentExe should be updated");
        UpdateService.CleanupOldUpdateFiles(currentExe);
        Assert(!File.Exists(oldExe), ".old should be cleaned up once unlocked");
        AssertEqual(0, Directory.GetFiles(tmp, "*.old").Length, "all .old files should be cleaned up");
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
});

// ─── SettingsService (DPAPI, fail-closed Load, Normalize) ──────────────────────

Add("SettingsService_PinDpapiProtectAndVerifyRoundTrip", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var settingsPath = Path.Combine(tmp, "settings.json");
        var svc = new SettingsService(settingsPath);
        var (hash, salt) = SettingsService.CreatePinHash("4829");
        var s = svc.Load();
        s.PinHash = hash;
        s.PinSalt = salt;
        svc.Save(s);

        var rawJson = File.ReadAllText(settingsPath);
        Assert(!rawJson.Contains(hash, StringComparison.Ordinal), "raw PinHash must not be stored in plaintext on disk");
        Assert(!rawJson.Contains(salt, StringComparison.Ordinal), "raw PinSalt must not be stored in plaintext on disk");
        Assert(rawJson.Contains("dpapi:", StringComparison.Ordinal), "settings.json should contain DPAPI-protected PIN fields");

        var svc2 = new SettingsService(settingsPath);
        var loaded = svc2.Load();
        Assert(SettingsService.VerifyPin("4829", loaded.PinHash, loaded.PinSalt), "correct PIN should verify after DPAPI round-trip");
        Assert(!SettingsService.VerifyPin("0000", loaded.PinHash, loaded.PinSalt), "wrong PIN should fail verification");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("SettingsService_LegacyPlaintextPinMigratesToDpapi", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var settingsPath = Path.Combine(tmp, "settings.json");
        var (hash, salt) = SettingsService.CreatePinHash("1357");
        File.WriteAllText(settingsPath, $$"""
            {
              "PinHash": "{{hash}}",
              "PinSalt": "{{salt}}"
            }
            """);

        var svc = new SettingsService(settingsPath);
        var loaded = svc.Load();
        Assert(SettingsService.VerifyPin("1357", loaded.PinHash, loaded.PinSalt), "legacy plaintext PIN should verify");

        var migratedJson = File.ReadAllText(settingsPath);
        Assert(!migratedJson.Contains(hash, StringComparison.Ordinal), "legacy PinHash should be migrated to DPAPI on disk");
        Assert(migratedJson.Contains("dpapi:", StringComparison.Ordinal), "migrated settings.json should contain dpapi: prefix");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("SettingsService_LoadFailClosed_PreservesOrLocksPinOnCorruptJson", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var settingsPath = Path.Combine(tmp, "settings.json");
        var svc = new SettingsService(settingsPath);
        var (hash, salt) = SettingsService.CreatePinHash("2468");
        var s = svc.Load();
        s.PinHash = hash;
        s.PinSalt = salt;
        svc.Save(s);

        // Reload after file corruption must preserve existing lock/PIN in memory.
        File.WriteAllText(settingsPath, "{ broken json");
        var reloaded = svc.Load();
        Assert(reloaded.PinHash is not null && reloaded.PinSalt is not null, "reload on corrupt JSON must not null out PIN");
        Assert(SettingsService.VerifyPin("2468", reloaded.PinHash, reloaded.PinSalt), "existing valid PIN should remain intact");

        // Cold load on corrupt existing file must fail-closed (non-null PIN sentinel, VerifyPin returns false).
        var coldSvc = new SettingsService(settingsPath);
        var coldLoaded = coldSvc.Load();
        Assert(coldLoaded.PinHash is not null && coldLoaded.PinSalt is not null, "cold load on corrupt settings.json must not fail-open to null PIN");
        Assert(!SettingsService.VerifyPin("2468", coldLoaded.PinHash, coldLoaded.PinSalt), "corrupt cold load must reject unlock attempts");

        // Corrupted DPAPI payload must also fail-closed.
        File.WriteAllText(settingsPath, """{"PinHash":"dpapi:AAAA","PinSalt":"dpapi:BBBB"}""");
        var dpapiFailSvc = new SettingsService(settingsPath);
        var dpapiFailLoaded = dpapiFailSvc.Load();
        Assert(dpapiFailLoaded.PinHash is not null && dpapiFailLoaded.PinSalt is not null, "corrupt DPAPI PIN must stay non-null");
        Assert(!SettingsService.VerifyPin("2468", dpapiFailLoaded.PinHash, dpapiFailLoaded.PinSalt), "corrupt DPAPI PIN must not verify");

        // Locked/unreadable existing settings.json must also fail-closed.
        using (new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedSvc = new SettingsService(settingsPath);
            var lockedLoaded = lockedSvc.Load();
            Assert(lockedLoaded.PinHash is not null && lockedLoaded.PinSalt is not null, "locked settings.json must not fail-open to null PIN");
            Assert(!SettingsService.VerifyPin("2468", lockedLoaded.PinHash, lockedLoaded.PinSalt), "locked cold load must reject unlock");
        }
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

Add("SettingsService_NormalizeClampsAndDefaults", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var settingsPath = Path.Combine(tmp, "settings.json");
        var svc = new SettingsService(settingsPath);
        var s = new AppSettings
        {
            MaxHistoryItems = 0,
            AutoLockMinutes = -10,
            Language = "  ",
            Theme = "",
            QuickPasteHotkey = "   "
        };
        svc.Save(s);

        var loaded = svc.Load();
        AssertEqual(10, loaded.MaxHistoryItems, "MaxHistoryItems clamped to >= 10");
        AssertEqual(0, loaded.AutoLockMinutes, "AutoLockMinutes clamped to >= 0");
        AssertEqual("en", loaded.Language, "Language defaulted");
        AssertEqual("Dark", loaded.Theme, "Theme defaulted");
        AssertEqual("Ctrl+Shift+V", loaded.QuickPasteHotkey, "QuickPasteHotkey defaulted");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

// ─── SecretDetector ────────────────────────────────────────────────────────────

Add("SecretDetector_DetectsJsonKeysPemAwsPatBearerUrlCreds", () =>
{
    Assert(SecretDetector.IsSensitive("{\"api_key\": \"my_secret_value\"}"), "JSON double-quoted api_key");
    Assert(SecretDetector.IsSensitive("{'password': 'secret123'}"), "JSON single-quoted password");
    Assert(SecretDetector.IsSensitive("-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAK"), "PEM RSA private key");
    Assert(SecretDetector.IsSensitive("-----BEGIN PRIVATE KEY-----"), "PEM PKCS8 private key");
    Assert(SecretDetector.IsSensitive("aws_key=AKIAIOSFODNN7EXAMPLE"), "AWS AKIA key");
    Assert(SecretDetector.IsSensitive("ASIA1234567890ABCDEF"), "AWS ASIA key");
    Assert(SecretDetector.IsSensitive("github_pat_11ABCDEFG0123456789_0123456789"), "GitHub fine-grained PAT");
    Assert(SecretDetector.IsSensitive("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload"), "Authorization Bearer");
    Assert(SecretDetector.IsSensitive("https://alice:s3cr3t@example.com/api"), "URL credentials");

    Assert(!SecretDetector.IsSensitive("https://example.com:8443/path"), "URL with port only should not trigger");
    Assert(!SecretDetector.IsSensitive("{\"name\": \"hello\", \"password\": \"\"}"), "empty JSON password should not trigger");
    Assert(!SecretDetector.IsSensitive("Regular clipboard text without secrets"), "benign text");
});

// ─── DatabaseService (DPAPI encryption, bounds, TryParse) ─────────────────────

Add("DatabaseService_EncryptsSensitiveClipsWithDpapiAndRoundTrips", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var dbPath = Path.Combine(tmp, "test.db");
        var imgDir = Path.Combine(tmp, "images");
        var db = new DatabaseService(dbPath, imgDir);
        db.Initialize();

        var clipId = db.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "sk-proj-secretvalue1234567890",
            OcrText = "token=abcd1234",
            IsSensitive = true,
            CreatedAt = DateTime.UtcNow
        });

        var imgId = db.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Image,
            ImagePath = Path.Combine(imgDir, "img.png"),
            IsSensitive = false,
            CreatedAt = DateTime.UtcNow
        });
        db.UpdateOcrText(imgId, "AKIAIOSFODNN7EXAMPLE", isSensitive: true);

        // Verify raw SQLite rows are DPAPI-protected, not plaintext.
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT TextContent, OcrText, IsSensitive FROM clips WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", clipId);
            using var reader = cmd.ExecuteReader();
            Assert(reader.Read(), "sensitive text row should exist");
            Assert(reader.GetString(0).StartsWith("dpapi:", StringComparison.Ordinal), "raw TextContent should be dpapi-encrypted");
            Assert(reader.GetString(1).StartsWith("dpapi:", StringComparison.Ordinal), "raw OcrText should be dpapi-encrypted");
            AssertEqual(1, reader.GetInt32(2), "IsSensitive");
        }

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT OcrText, IsSensitive FROM clips WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", imgId);
            using var reader = cmd.ExecuteReader();
            Assert(reader.Read(), "OCR image row should exist");
            Assert(reader.GetString(0).StartsWith("dpapi:", StringComparison.Ordinal), "OCR sensitive text should be dpapi-encrypted");
            AssertEqual(1, reader.GetInt32(1), "image clip marked sensitive");
        }

        var clips = db.GetRecentClips(null, 10);
        var textClip = clips.Find(c => c.Id == clipId)!;
        AssertEqual("sk-proj-secretvalue1234567890", textClip.TextContent, "decrypted TextContent");
        AssertEqual("token=abcd1234", textClip.OcrText, "decrypted OcrText");
        var imgClip = clips.Find(c => c.Id == imgId)!;
        Assert(imgClip.IsSensitive, "image clip should be sensitive");
        AssertEqual("AKIAIOSFODNN7EXAMPLE", imgClip.OcrText, "decrypted image OcrText");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

Add("DatabaseService_DeleteRecentUnpinnedClips_BoundsAndTryParse", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var dbPath = Path.Combine(tmp, "test.db");
        var imgDir = Path.Combine(tmp, "images");
        var db = new DatabaseService(dbPath, imgDir);
        db.Initialize();

        AssertThrows<ArgumentOutOfRangeException>(() => db.DeleteRecentUnpinnedClips(TimeSpan.FromSeconds(-1)));

        var unpinnedId = db.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "unpinned",
            CreatedAt = DateTime.UtcNow
        });
        var starredId = db.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "starred",
            IsStarred = true,
            CreatedAt = DateTime.UtcNow
        });

        db.DeleteRecentUnpinnedClips(TimeSpan.MaxValue);
        var remaining = db.GetRecentClips(null, 10);
        AssertEqual(1, remaining.Count, "only starred clip should remain");
        AssertEqual(starredId, remaining[0].Id, "remaining clip id");

        // Corrupt CreatedAt in DB should not throw DateTime.Parse.
        var boardId = db.CreateBoard("B1");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE clips SET CreatedAt = 'invalid-date' WHERE Id = $id; UPDATE boards SET CreatedAt = 'bad-date' WHERE Id = $bid;";
            cmd.Parameters.AddWithValue("$id", starredId);
            cmd.Parameters.AddWithValue("$bid", boardId);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var parsedClips = db.GetRecentClips(null, 10);
        var parsedBoards = db.GetBoards();
        AssertEqual(1, parsedClips.Count, "GetRecentClips handles invalid CreatedAt");
        AssertEqual(1, parsedBoards.Count, "GetBoards handles invalid CreatedAt");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

Add("DatabaseService_EnsureDefaultBoardAndGetAllPinnedClips", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var dbPath = Path.Combine(tmp, "pinned.db");
        var imgDir = Path.Combine(tmp, "images");
        var db = new DatabaseService(dbPath, imgDir);
        db.Initialize();

        var defaultBoardId = db.EnsureDefaultBoard("Pinned");
        Assert(defaultBoardId > 0, "EnsureDefaultBoard creates a board when none exists");
        var sameBoardId = db.EnsureDefaultBoard("Other");
        AssertEqual(defaultBoardId, sameBoardId, "EnsureDefaultBoard reuses existing board");

        var c1 = db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "clip1", CreatedAt = DateTime.UtcNow.AddMinutes(-2) });
        var c2 = db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "clip2", CreatedAt = DateTime.UtcNow.AddMinutes(-1) });
        db.PinClipToBoard(c1, defaultBoardId);

        var pinned = db.GetAllPinnedClips();
        AssertEqual(1, pinned.Count, "GetAllPinnedClips returns only pinned clips");
        AssertEqual(c1, pinned[0].Id, "pinned clip id matches");

        db.UnpinClip(c1);
        AssertEqual(0, db.GetAllPinnedClips().Count, "UnpinClip removes clip from GetAllPinnedClips");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

Add("SettingsService_MainWindowHotkeyAndSensitiveRetentionDefaults", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var path = Path.Combine(tmp, "settings.json");
        var svc = new SettingsService(path);
        var loaded = svc.Load();
        AssertEqual("Ctrl+Shift+V", loaded.QuickPasteHotkey, "default QuickPasteHotkey");
        AssertEqual("Ctrl+Shift+M", loaded.MainWindowHotkey, "default MainWindowHotkey");
        AssertEqual(false, loaded.AutoDeleteSensitiveClips, "AutoDeleteSensitiveClips defaults to false");
        AssertEqual(true, loaded.ManageWindowsClipboardHistory, "ManageWindowsClipboardHistory defaults to true");

        loaded.MainWindowHotkey = "Ctrl+Alt+V";
        loaded.AutoDeleteSensitiveClips = true;
        loaded.ManageWindowsClipboardHistory = false;
        svc.Save(loaded);

        var reloaded = new SettingsService(path).Load();
        AssertEqual("Ctrl+Alt+V", reloaded.MainWindowHotkey, "MainWindowHotkey persists");
        AssertEqual(true, reloaded.AutoDeleteSensitiveClips, "AutoDeleteSensitiveClips persists");
        AssertEqual(false, reloaded.ManageWindowsClipboardHistory, "ManageWindowsClipboardHistory persists");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

// ─── BackupService (symlinks, reserved names, ImagePath remap, atomic rollback)

Add("BackupService_RejectsUnixSymlinkAndWindowsReservedNames", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var dbPath = Path.Combine(tmp, "db.db");
        var imgDir = Path.Combine(tmp, "images");
        var db = new DatabaseService(dbPath, imgDir);
        db.Initialize();

        var srcDb = Path.Combine(tmp, "src.db");
        db.BackupTo(srcDb);
        var dbBytes = File.ReadAllBytes(srcDb);

        // Symlink entry (Unix S_IFLNK = 0xA000 in high 16 bits of ExternalAttributes)
        var symlinkZip = Path.Combine(tmp, "symlink.zip");
        using (var archive = ZipFile.Open(symlinkZip, ZipArchiveMode.Create))
        {
            var e1 = archive.CreateEntry("smartclipvault.db");
            using (var s = e1.Open()) s.Write(dbBytes);

            var e2 = archive.CreateEntry("images/link.png");
            e2.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            using (var s = e2.Open()) s.Write([0x01]);
        }

        using var backup = new BackupService(db, imgDir);
        AssertThrows<InvalidDataException>(() => backup.RestoreAsync(symlinkZip).GetAwaiter().GetResult(), "symbolic link");

        foreach (var badName in new[] { "images/CON.png", "images/nul.txt", "images/com1/a.png", "images/LPT9.png" })
        {
            var reservedZip = Path.Combine(tmp, $"reserved_{Guid.NewGuid():N}.zip");
            using (var archive = ZipFile.Open(reservedZip, ZipArchiveMode.Create))
            {
                var e1 = archive.CreateEntry("smartclipvault.db");
                using (var s = e1.Open()) s.Write(dbBytes);
                var e2 = archive.CreateEntry(badName);
                using (var s = e2.Open()) s.Write([0x01]);
            }
            AssertThrows<InvalidDataException>(() => backup.RestoreAsync(reservedZip).GetAwaiter().GetResult(), "reserved");
        }
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

Add("BackupService_RestoreRemapsImagePathAndAtomicRollbackOnFailure", () =>
{
    var tmp = MakeTempDir();
    try
    {
        // Build source backup with an image path from another location
        var srcDir = Path.Combine(tmp, "src");
        var srcImgDir = Path.Combine(srcDir, "images");
        Directory.CreateDirectory(srcImgDir);
        var srcDb = new DatabaseService(Path.Combine(srcDir, "src.db"), srcImgDir);
        srcDb.Initialize();

        var backupImgFile = Path.Combine(srcImgDir, "restored.png");
        File.WriteAllBytes(backupImgFile, [0x89, 0x50, 0x4E, 0x47]);
        srcDb.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Image,
            ImagePath = @"C:\AnotherUser\OldFolder\images\restored.png",
            CreatedAt = DateTime.UtcNow
        });
        srcDb.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "from-backup",
            CreatedAt = DateTime.UtcNow
        });

        var zipPath = Path.Combine(tmp, "backup.zip");
        using (var srcBackup = new BackupService(srcDb, srcImgDir))
        {
            srcBackup.ExportAsync(zipPath, includeImages: true).GetAwaiter().GetResult();
        }

        // Restore into target DB with a different image directory
        var dstDir = Path.Combine(tmp, "dst");
        var dstImgDir = Path.Combine(dstDir, "images");
        Directory.CreateDirectory(dstImgDir);
        var dstDb = new DatabaseService(Path.Combine(dstDir, "dst.db"), dstImgDir);
        dstDb.Initialize();
        dstDb.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "original-live",
            CreatedAt = DateTime.UtcNow
        });

        using var dstBackup = new BackupService(dstDb, dstImgDir);
        dstBackup.RestoreAsync(zipPath).GetAwaiter().GetResult();

        var restoredClips = dstDb.GetRecentClips(null, 10);
        var restoredImgClip = restoredClips.Find(c => c.ContentType == ClipContentType.Image)!;
        AssertEqual(Path.GetFullPath(Path.Combine(dstImgDir, "restored.png")), restoredImgClip.ImagePath, "remapped ImagePath");
        Assert(File.Exists(Path.Combine(dstImgDir, "restored.png")), "restored image file exists");

        // Now test atomic rollback when target image copy fails (locked target file)
        var lockedZip = Path.Combine(tmp, "rollback_test.zip");
        var rbSrcDir = Path.Combine(tmp, "rb_src");
        var rbSrcImgDir = Path.Combine(rbSrcDir, "images");
        Directory.CreateDirectory(rbSrcImgDir);
        var rbDb = new DatabaseService(Path.Combine(rbSrcDir, "rb.db"), rbSrcImgDir);
        rbDb.Initialize();
        File.WriteAllBytes(Path.Combine(rbSrcImgDir, "extra.png"), [0x01, 0x02]);
        File.WriteAllBytes(Path.Combine(rbSrcImgDir, "restored.png"), [0xAA, 0xBB]);
        rbDb.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "should-not-persist",
            CreatedAt = DateTime.UtcNow
        });
        using (var rbBackup = new BackupService(rbDb, rbSrcImgDir))
        {
            rbBackup.ExportAsync(lockedZip, includeImages: true).GetAwaiter().GetResult();
        }

        var lockedFilePath = Path.Combine(dstImgDir, "restored.png");
        using (new FileStream(lockedFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertThrows<IOException>(() => dstBackup.RestoreAsync(lockedZip).GetAwaiter().GetResult());
        }

        // Verify DB rolled back to "from-backup" and "extra.png" did not remain
        var postFailClips = dstDb.GetRecentClips(null, 10);
        Assert(postFailClips.Exists(c => c.TextContent == "from-backup"), "DB should roll back to pre-restore clip");
        Assert(!postFailClips.Exists(c => c.TextContent == "should-not-persist"), "failed restore DB state must be rolled back");
        Assert(!File.Exists(Path.Combine(dstImgDir, "extra.png")), "newly copied image should be deleted on rollback");
        Assert(File.ReadAllBytes(lockedFilePath).AsSpan().SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }), "existing image must retain original bytes");

        dstBackup.Dispose();
        AssertThrows<ObjectDisposedException>(() => dstBackup.ExportAsync(zipPath).GetAwaiter().GetResult());
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

// ─── ClipboardMonitorService, OcrService, PasteHelper ──────────────────────────

Add("ClipboardMonitorService_ResetDeduplicationAndCrossThreadDispose", () =>
{
    ClipboardMonitorService? monitor = null;
    Exception? staError = null;
    using var started = new ManualResetEventSlim(false);
    var staThread = new Thread(() =>
    {
        try
        {
            monitor = new ClipboardMonitorService();
            monitor.Start();
        }
        catch (Exception ex)
        {
            staError = ex;
        }
        finally
        {
            started.Set();
        }
    });
    staThread.SetApartmentState(ApartmentState.STA);
    staThread.Start();
    Assert(started.Wait(TimeSpan.FromSeconds(5)), "STA thread should start monitor");
    if (staError is not null)
        throw staError;

    // Cross-thread Dispose must not deadlock when STA thread has already exited without a message loop.
    monitor!.ResetDeduplicationState();
    var disposeTask = Task.Run(() => monitor.Dispose());
    Assert(disposeTask.Wait(TimeSpan.FromSeconds(3)), "cross-thread Dispose must complete without deadlocking");
});

Add("OcrService_ValidatesContainedPathsAndDisposesCleanly", () =>
{
    var tmp = MakeTempDir();
    try
    {
        var db = new DatabaseService(Path.Combine(tmp, "ocr.db"), Path.Combine(tmp, "images"));
        db.Initialize();
        using var ocr = new OcrService(db, Path.Combine(tmp, "images"));
        ocr.Enqueue(new ClipItem
        {
            Id = 1,
            ContentType = ClipContentType.Image,
            ImagePath = Path.Combine(tmp, "images", "..", "outside.png")
        });
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(tmp, recursive: true);
    }
});

Add("PasteHelper_LoadBitmapRejectsOversizedHeaderAndLoadsValidPng", () =>
{
    var tmp = MakeTempDir();
    try
    {
        // Valid 1x1 transparent PNG
        byte[] valid1x1Png =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
            0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54,
            0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00, 0x05, 0x00, 0x01,
            0x0D, 0x0A, 0x2D, 0xB4,
            0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44,
            0xAE, 0x42, 0x60, 0x82
        ];

        var validPath = Path.Combine(tmp, "valid.png");
        File.WriteAllBytes(validPath, valid1x1Png);
        var loaded = PasteHelper.LoadBitmapFromValidatedPath(validPath, null, null);
        Assert(loaded is not null, "valid 1x1 PNG should load");

        // Patch IHDR width/height to 20000 x 20000 with valid CRC
        var oversized = (byte[])valid1x1Png.Clone();
        oversized[16] = 0x00; oversized[17] = 0x00; oversized[18] = 0x4E; oversized[19] = 0x20; // 20000
        oversized[20] = 0x00; oversized[21] = 0x00; oversized[22] = 0x4E; oversized[23] = 0x20; // 20000
        var crc = ComputeCrc32(oversized.AsSpan(12, 17));
        oversized[29] = (byte)(crc >> 24);
        oversized[30] = (byte)(crc >> 16);
        oversized[31] = (byte)(crc >> 8);
        oversized[32] = (byte)crc;

        var oversizedPath = Path.Combine(tmp, "oversized.png");
        File.WriteAllBytes(oversizedPath, oversized);
        var rejected = PasteHelper.LoadBitmapFromValidatedPath(oversizedPath, null, null);
        Assert(rejected is null, "oversized 20000x20000 PNG must be rejected before decoding");
    }
    finally { Directory.Delete(tmp, recursive: true); }
});

static uint ComputeCrc32(ReadOnlySpan<byte> data)
{
    uint crc = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
    }
    return ~crc;
}

// ─── SettingsService AutoStart Fallback ────────────────────────────────────────

Add("SettingsService_ApplyAutoStartCore_WhenEnabled_ConfiguresBothPrimaryAndFallback", () =>
{
    var calls = new List<(string Target, bool Enable)>();
    var ok = SettingsService.ApplyAutoStartCore(
        true,
        @"C:\App\SmartClipVault.exe",
        (en, _) => { calls.Add(("reg", en)); return true; },
        (en, _) => { calls.Add(("lnk", en)); return true; });

    Assert(ok, "expected ApplyAutoStartCore to succeed");
    AssertEqual(2, calls.Count, "call count");
    AssertEqual(("reg", true), calls[0], "registry enable");
    AssertEqual(("lnk", true), calls[1], "shortcut fallback enable");
});

Add("SettingsService_ApplyAutoStartCore_WhenRegistryFails_FallsBackToShortcut", () =>
{
    var calls = new List<(string Target, bool Enable)>();
    var ok = SettingsService.ApplyAutoStartCore(
        true,
        @"C:\App\SmartClipVault.exe",
        (en, _) => { calls.Add(("reg", en)); return false; },
        (en, _) => { calls.Add(("lnk", en)); return true; });

    Assert(ok, "expected fallback shortcut to succeed");
    AssertEqual(2, calls.Count, "call count");
    AssertEqual(("reg", true), calls[0], "registry attempt");
    AssertEqual(("lnk", true), calls[1], "shortcut fallback");
});

Add("SettingsService_ApplyAutoStartCore_WhenShortcutFails_RegistryStillSucceeds", () =>
{
    var calls = new List<(string Target, bool Enable)>();
    var ok = SettingsService.ApplyAutoStartCore(
        true,
        @"C:\App\SmartClipVault.exe",
        (en, _) => { calls.Add(("reg", en)); return true; },
        (en, _) => { calls.Add(("lnk", en)); return false; });

    Assert(ok, "expected primary registry to still succeed");
    AssertEqual(2, calls.Count, "call count");
    AssertEqual(("reg", true), calls[0], "registry enable");
    AssertEqual(("lnk", true), calls[1], "shortcut attempt");
});

Add("SettingsService_ApplyAutoStartCore_WhenBothFail_ReturnsFalse", () =>
{
    var ok = SettingsService.ApplyAutoStartCore(
        true,
        @"C:\App\SmartClipVault.exe",
        (_, _) => false,
        (_, _) => false);

    Assert(!ok, "expected failure when both primary and fallback fail");
});

Add("SettingsService_ApplyAutoStartCore_WhenDisabled_ClearsBoth", () =>
{
    var calls = new List<(string Target, bool Enable)>();
    var ok = SettingsService.ApplyAutoStartCore(
        false,
        @"C:\App\SmartClipVault.exe",
        (en, _) => { calls.Add(("reg", en)); return true; },
        (en, _) => { calls.Add(("lnk", en)); return true; });

    Assert(ok, "expected disable to succeed");
    AssertEqual(2, calls.Count, "call count");
    AssertEqual(("reg", false), calls[0], "registry disable");
    AssertEqual(("lnk", false), calls[1], "shortcut disable");
});

Add("SettingsService_TryUpdateStartupShortcutAt_CreatesAndDeletesLnkFile", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"scv_startup_{Guid.NewGuid():N}");
    try
    {
        var fakeExe = Environment.ProcessPath ?? @"C:\Windows\System32\notepad.exe";
        Assert(SettingsService.TryUpdateStartupShortcutAt(dir, true, fakeExe), "create shortcut");
        var lnkPath = Path.Combine(dir, "SmartClipVault.lnk");
        Assert(File.Exists(lnkPath), "shortcut file should exist");
        Assert(new FileInfo(lnkPath).Length > 0, "shortcut file should be non-empty");

        Assert(SettingsService.TryUpdateStartupShortcutAt(dir, false, fakeExe), "delete shortcut");
        Assert(!File.Exists(lnkPath), "shortcut file should be deleted");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

// ─── PlaceholderService ────────────────────────────────────────────────────────

Add("PlaceholderService_ParseVariables_InputMultilineSelectAndDeduplication", () =>
{
    var tpl = "Lang: {{input:Language=C#}} / {{input:Language}} | Tone: {{select:Tone=Formal|Casual|Concise}} | Notes: {{multiline:Notes}}";
    var vars = PlaceholderService.ParseVariables(tpl);
    AssertEqual(3, vars.Count, "deduplicated variable count");
    AssertEqual("Language", vars[0].Label, "var 0 label");
    AssertEqual(PromptVariableKind.Text, vars[0].Kind, "var 0 kind");
    AssertEqual("C#", vars[0].DefaultValue, "var 0 default");
    AssertEqual("Tone", vars[1].Label, "var 1 label");
    AssertEqual(PromptVariableKind.Select, vars[1].Kind, "var 1 kind");
    AssertEqual(3, vars[1].Options.Count, "var 1 options count");
    AssertEqual("Formal", vars[1].DefaultValue, "var 1 default");
    AssertEqual("Notes", vars[2].Label, "var 2 label");
    AssertEqual(PromptVariableKind.Multiline, vars[2].Kind, "var 2 kind");
});

Add("PlaceholderService_Expand_BuiltInTokensAndSinglePassNoReExpansion", () =>
{
    var tpl = "Date={{date}} Clip={{clip}} Clipboard={{CLIPBOARD}}";
    var result = PlaceholderService.Expand(tpl, "{{date}} raw");
    Assert(result.Contains("Clip={{date}} raw", StringComparison.Ordinal), "clip should not be re-expanded");
    Assert(result.Contains("Clipboard={{date}} raw", StringComparison.Ordinal), "clipboard should not be re-expanded");
    Assert(!result.StartsWith("Date={{date}}", StringComparison.Ordinal), "date token should expand");

    var uuidResult = PlaceholderService.Expand("ID={{uuid}}");
    Assert(Guid.TryParse(uuidResult["ID=".Length..], out _), "uuid should be valid GUID");
});

Add("PlaceholderService_Expand_InteractiveVariablesWithOverridesAndDefaults", () =>
{
    var tpl = "Review {{input:Language=C#}} ({{select:Mode=Fast|Deep}}) for {{input:Language}}: {{clip}}";
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["input:Language"] = "Rust",
        ["select:Mode"] = "Deep"
    };
    var result = PlaceholderService.Expand(tpl, "fn main() {}", values);
    AssertEqual("Review Rust (Deep) for Rust: fn main() {}", result, "expanded result");

    var defaultOnly = PlaceholderService.Expand(tpl, "code");
    AssertEqual("Review C# (Fast) for C#: code", defaultOnly, "default fallback result");
});

Add("PlaceholderService_RequiresClip_DetectsClipAndClipboardCaseInsensitively", () =>
{
    Assert(PlaceholderService.RequiresClip("Summarize {{CLIP}}"), "should detect {{CLIP}}");
    Assert(PlaceholderService.RequiresClip("Use {{Clipboard}}"), "should detect {{Clipboard}}");
    Assert(!PlaceholderService.RequiresClip("Hello {{input:Name}}"), "should be false when no clip token");
});

Add("PlaceholderService_Expand_UnknownTokensPreserved", () =>
{
    var result = PlaceholderService.Expand("Keep {{unknown_token}} intact");
    AssertEqual("Keep {{unknown_token}} intact", result, "unknown token preserved");
});

Add("SecretDetector_Redact_MasksSecretsAndCounts", () =>
{
    var input = "key=sk-1234567890abcdefghij123456 and jwt=eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.sig123";
    var redacted = SecretDetector.Redact(input, out var count);
    Assert(count >= 2, $"expected at least 2 secrets redacted, got {count}");
    Assert(!redacted.Contains("sk-1234567890", StringComparison.Ordinal), "OpenAI key should be redacted");
    Assert(!redacted.Contains("eyJhbGciOiJIUzI1NiJ9", StringComparison.Ordinal), "JWT should be redacted");
    Assert(redacted.Contains("[REDACTED_API_KEY]", StringComparison.Ordinal), "API key marker missing");
    Assert(redacted.Contains("[REDACTED_JWT]", StringComparison.Ordinal), "JWT marker missing");
});

Add("PromptMemoryService_SaveAndLoadRoundTrip", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-pm-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var path = Path.Combine(dir, "prompt-vars.json");
        PromptMemoryService.SaveValues(new Dictionary<string, string>
        {
            ["input:Language"] = "TypeScript",
            ["select:Tone"] = "Concise"
        }, path);

        var loaded = PromptMemoryService.Load(path);
        AssertEqual("TypeScript", loaded["input:Language"], "loaded Language");
        AssertEqual("Concise", loaded["select:Tone"], "loaded Tone");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("DatabaseService_SavedPromptsCrudAndUseCount", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-sp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var created = db.SavePromptAsync("My Review", "Review {{clip}}").GetAwaiter().GetResult();
        Assert(created.Id > 0, "saved prompt id should be > 0");

        db.IncrementSavedPromptUseCountAsync(created.Id).GetAwaiter().GetResult();
        var updated = db.SavePromptAsync("My Review", "Review {{input:Lang=C#}}: {{clip}}").GetAwaiter().GetResult();
        AssertEqual(created.Id, updated.Id, "upsert by title should reuse id");

        var list = db.GetSavedPromptsAsync().GetAwaiter().GetResult();
        AssertEqual(1, list.Count, "saved prompts count");
        AssertEqual(1L, list[0].UseCount, "use count incremented");
        AssertEqual("Review {{input:Lang=C#}}: {{clip}}", list[0].Content, "content updated");

        db.DeleteSavedPromptAsync(created.Id).GetAwaiter().GetResult();
        var afterDelete = db.GetSavedPromptsAsync().GetAwaiter().GetResult();
        AssertEqual(0, afterDelete.Count, "saved prompts count after delete");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("PlaceholderService_Conditionals_IfClipAndIfVariable", () =>
{
    var tpl = "Header{{#if clip}}\nClip: {{clip}}{{/if}}{{#if Notes}}\nNotes: {{input:Notes}}{{/if}}";
    var withBoth = PlaceholderService.Expand(tpl, "hello", new Dictionary<string, string> { ["Notes"] = "check" });
    AssertEqual("Header\nClip: hello\nNotes: check", withBoth, "both truthy");

    var withNeither = PlaceholderService.Expand(tpl, "   ", new Dictionary<string, string> { ["Notes"] = "" });
    AssertEqual("Header", withNeither, "neither truthy");
});

Add("PlaceholderService_Filters_TrimLinesRedactJsonPretty", () =>
{
    var trimmedUpper = PlaceholderService.Expand("{{clip|trim|upper}}", "  hello  ");
    AssertEqual("HELLO", trimmedUpper, "trim + upper");

    var lines2 = PlaceholderService.Expand("{{clip|lines:2}}", "a\nb\nc\nd");
    AssertEqual($"a{Environment.NewLine}b", lines2, "lines:2");

    var redacted = PlaceholderService.Expand("{{clip|redact}}", "token=sk-1234567890abcdefghij123456");
    Assert(redacted.Contains("[REDACTED_API_KEY]", StringComparison.Ordinal), "redact filter");

    var pretty = PlaceholderService.Expand("{{clip|json_pretty}}", "{\"a\":1}");
    Assert(pretty.Contains('\n'), "json_pretty should indent");
});

Add("PromptLibraryService_ExportAndImportRoundTrip", () =>
{
    var prompts = new List<SavedPrompt>
    {
        new() { Title = "Code Review", Content = "Review {{clip}}", Trigger = "/rev" },
        new() { Title = "Translate", Content = "Translate {{clip}}", Trigger = "/tr" }
    };
    var json = PromptLibraryService.ExportToJson(prompts);
    var imported = PromptLibraryService.ImportFromJson(json);
    AssertEqual(2, imported.Count, "imported count");
    AssertEqual("Code Review", imported[0].Title, "title 0");
    AssertEqual("/rev", imported[0].Trigger, "trigger 0");
    AssertEqual("/tr", imported[1].Trigger, "trigger 1");
});

Add("DatabaseService_SavedPrompts_TriggerPersistence", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-spt-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();
        var saved = db.SavePromptAsync("Quick Review", "Review {{clip}}", "/rev").GetAwaiter().GetResult();
        AssertEqual("/rev", saved.Trigger, "returned trigger");
        var list = db.GetSavedPromptsAsync().GetAwaiter().GetResult();
        AssertEqual("/rev", list[0].Trigger, "persisted trigger");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("ClipDiffService_AreEquivalent_ExactAndIgnoreWhitespace", () =>
{
    Assert(ClipDiffService.AreEquivalent("hello", "hello"), "exact match");
    Assert(!ClipDiffService.AreEquivalent("hello  world", "hello world", ignoreWhitespace: false), "strict whitespace mismatch");
    Assert(ClipDiffService.AreEquivalent("hello  \n world", "hello world", ignoreWhitespace: true), "ignore whitespace match");
});

Add("ClipDiffService_ComputeLineDiff_DetectsAddedRemovedUnchanged", () =>
{
    var diff = ClipDiffService.ComputeLineDiff("a\nb\nc", "a\nx\nc\nd");
    Assert(diff.Any(d => d.Kind == DiffLineKind.Unchanged && d.Text == "a"), "line a unchanged");
    Assert(diff.Any(d => d.Kind == DiffLineKind.Removed && d.Text == "b"), "line b removed");
    Assert(diff.Any(d => d.Kind == DiffLineKind.Added && d.Text == "x"), "line x added");
    Assert(diff.Any(d => d.Kind == DiffLineKind.Added && d.Text == "d"), "line d added");
});

Add("ClipDiffService_FindDuplicateClipIds_KeepsNewestAndPinnedStarred", () =>
{
    var now = DateTime.UtcNow;
    var clips = new List<ClipItem>
    {
        new() { Id = 1, ContentType = ClipContentType.Text, TextContent = "dup", CreatedAt = now.AddMinutes(-10) },
        new() { Id = 2, ContentType = ClipContentType.Text, TextContent = "dup", CreatedAt = now.AddMinutes(-1) },
        new() { Id = 3, ContentType = ClipContentType.Text, TextContent = "pinned", CreatedAt = now.AddMinutes(-20), PinBoardId = 1 },
        new() { Id = 4, ContentType = ClipContentType.Text, TextContent = "pinned", CreatedAt = now.AddMinutes(-2) }
    };

    var toDelete = ClipDiffService.FindDuplicateClipIds(clips);
    AssertEqual(2, toDelete.Count, "should delete older 'dup' (1) and unpinned 'pinned' (4)");
    Assert(toDelete.Contains(1), "should delete older unpinned dup");
    Assert(toDelete.Contains(4), "should delete unpinned copy when pinned copy exists");
});

Add("SecretDetector_CustomRedactTerms_MasksConfiguredTerms", () =>
{
    try
    {
        SecretDetector.ConfigureCustomTerms(new[] { "@internal.corp", "ProjectPhoenix" });
        var redacted = SecretDetector.Redact("Contact alice@internal.corp about projectphoenix.", out var count);
        AssertEqual(2, count, "custom redact count");
        Assert(!redacted.Contains("@internal.corp", StringComparison.OrdinalIgnoreCase), "domain redacted");
        Assert(!redacted.Contains("projectphoenix", StringComparison.OrdinalIgnoreCase), "project name redacted");
        Assert(redacted.Contains("[REDACTED_CUSTOM]", StringComparison.Ordinal), "custom marker used");
    }
    finally
    {
        SecretDetector.ConfigureCustomTerms(null);
    }
});

Add("ClipDiffService_ComputeSimilarity_And_FindSimilarClipPairs", () =>
{
    var exact = ClipDiffService.ComputeSimilarity("hello world", "hello world");
    AssertEqual(1.0, exact, "exact similarity");

    var near = ClipDiffService.ComputeSimilarity("Error in module UserService at line 42", "Error in module UserService at line 43");
    Assert(near >= 0.85 && near < 1.0, $"expected near similarity in [0.85, 1.0), got {near}");

    var now = DateTime.UtcNow;
    var clips = new List<ClipItem>
    {
        new() { Id = 10, ContentType = ClipContentType.Text, TextContent = "Error in module UserService at line 42", CreatedAt = now.AddMinutes(-5) },
        new() { Id = 11, ContentType = ClipContentType.Text, TextContent = "Error in module UserService at line 43", CreatedAt = now.AddMinutes(-1) },
        new() { Id = 12, ContentType = ClipContentType.Text, TextContent = "Completely unrelated text about weather", CreatedAt = now }
    };

    var pairs = ClipDiffService.FindSimilarClipPairs(clips, minSimilarity: 0.85);
    AssertEqual(1, pairs.Count, "similar pair count");
    AssertEqual(11L, pairs[0].Newer.Id, "newer id");
    AssertEqual(10L, pairs[0].Older.Id, "older id");
});

Add("DatabaseService_TryBumpRecentDuplicateClip_UpdatesTimestampWithoutDuplicating", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-bump-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var firstTime = DateTime.UtcNow.AddMinutes(-30);
        var id1 = db.InsertClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "bump-me",
            CreatedAt = firstTime
        });

        var secondTime = DateTime.UtcNow;
        var bumpedId = db.TryBumpRecentDuplicateClip(new ClipItem
        {
            ContentType = ClipContentType.Text,
            TextContent = "bump-me",
            CreatedAt = secondTime
        });

        AssertEqual(id1, bumpedId, "should return existing clip id");
        var recent = db.GetRecentClips(null, 10);
        AssertEqual(1, recent.Count, "should not insert duplicate row");
        Assert(recent[0].CreatedAt > firstTime, "timestamp should be bumped");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("SettingsService_OcrSnipHotkeyAndAutoDedupeDefaults", () =>
{
    var s = new AppSettings();
    AssertEqual("Ctrl+Shift+O", s.OcrSnipHotkey, "default OCR Snip hotkey");
    Assert(!s.AutoDeduplicateHistory, "AutoDeduplicateHistory default false");
});

Add("PlaceholderService_IncludeResolver_And_CycleProtection", () =>
{
    string? Resolve(string name) => name switch
    {
        "Role" => "You are a {{input:RoleName=Senior Dev}}.",
        "CycleA" => "A->{{include:CycleB}}",
        "CycleB" => "B->{{include:CycleA}}",
        _ => null
    };

    var expanded = PlaceholderService.Expand("{{include:Role}} Review: {{clip}}", "code", null, Resolve);
    AssertEqual("You are a Senior Dev. Review: code", expanded, "nested include with variable");

    var cycleSafe = PlaceholderService.Expand("Start:{{include:CycleA}}", null, null, Resolve);
    AssertEqual("Start:A->B->", cycleSafe, "cycle should terminate cleanly without infinite loop");
});

Add("PlaceholderService_BoardResolver_InjectsBoardContext", () =>
{
    string? ResolveBoard(string board) => board.Equals("Rules", StringComparison.OrdinalIgnoreCase)
        ? "Rule 1\n\nRule 2"
        : null;

    var expanded = PlaceholderService.Expand("Rules:\n{{board:Rules}}\n\nCode:\n{{clip}}", "fn()", null, null, ResolveBoard);
    AssertEqual("Rules:\nRule 1\n\nRule 2\n\nCode:\nfn()", expanded, "board context injected");
});

Add("DatabaseService_PromptVersionHistory_SavesAndRestores", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-pver-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var p1 = db.SavePromptAsync("Reviewer", "v1 {{clip}}", "/rev").GetAwaiter().GetResult();
        db.SavePromptAsync("Reviewer", "v2 {{clip}}", "/rev2").GetAwaiter().GetResult();

        var versions = db.GetPromptVersionsAsync(p1.Id).GetAwaiter().GetResult();
        AssertEqual(1, versions.Count, "should have 1 saved previous version");
        AssertEqual("v1 {{clip}}", versions[0].Content, "version content");

        var restored = db.RestorePromptVersionAsync(p1.Id, versions[0].Id).GetAwaiter().GetResult();
        Assert(restored, "restore should succeed");

        var current = db.ResolveSavedPromptContent("Reviewer");
        AssertEqual("v1 {{clip}}", current, "restored content");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("PromptMemoryService_Profiles_SaveLoadDeleteRoundTrip", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-prof-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var path = Path.Combine(dir, "profiles.json");
        PromptMemoryService.SaveProfile("C# Strict", new Dictionary<string, string> { ["input:Lang"] = "C#" }, path);
        PromptMemoryService.SaveProfile("React Perf", new Dictionary<string, string> { ["input:Lang"] = "TypeScript" }, path);

        var loaded = PromptMemoryService.LoadProfiles(path);
        AssertEqual(2, loaded.Count, "profile count");
        AssertEqual("C#", loaded["C# Strict"]["input:Lang"], "C# profile value");

        PromptMemoryService.DeleteProfile("C# Strict", path);
        var afterDel = PromptMemoryService.LoadProfiles(path);
        AssertEqual(1, afterDel.Count, "profile count after delete");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("PlaceholderService_CodeblockLineNumbersQuoteAndLastOutput", () =>
{
    var cb = PlaceholderService.Expand("{{clip|codeblock:cs}}", "var x = 1;");
    AssertEqual($"```cs{Environment.NewLine}var x = 1;{Environment.NewLine}```", cb, "codeblock filter");

    var ln = PlaceholderService.Expand("{{clip|line_numbers}}", "a\nb");
    AssertEqual($"1: a{Environment.NewLine}2: b", ln, "line_numbers filter");

    var qt = PlaceholderService.Expand("{{clip|quote}}", "a\nb");
    AssertEqual($"> a{Environment.NewLine}> b", qt, "quote filter");

    PlaceholderService.SetLastOutput("step1-result");
    var lo = PlaceholderService.Expand("Prev={{last_output}}");
    AssertEqual("Prev=step1-result", lo, "last_output token");
    PlaceholderService.SetLastOutput(null);
});

Add("DatabaseService_SavedPrompts_TagsAndPinOrdering", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-tagpin-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var p1 = db.SavePromptAsync("Popular", "A", null, "#general", isPinned: false).GetAwaiter().GetResult();
        db.IncrementSavedPromptUseCountAsync(p1.Id).GetAwaiter().GetResult();
        db.IncrementSavedPromptUseCountAsync(p1.Id).GetAwaiter().GetResult();

        var p2 = db.SavePromptAsync("PinnedOne", "B", "/pin", "#code #review", isPinned: true).GetAwaiter().GetResult();
        var list = db.GetSavedPromptsAsync().GetAwaiter().GetResult();

        AssertEqual(2, list.Count, "prompt count");
        AssertEqual(p2.Id, list[0].Id, "pinned prompt should sort first despite lower use count");
        AssertEqual("#code #review", list[0].Tags, "tags persisted");
        Assert(list[0].IsPinned, "IsPinned persisted");

        db.SetSavedPromptPinnedAsync(p2.Id, false).GetAwaiter().GetResult();
        var afterUnpin = db.GetSavedPromptsAsync().GetAwaiter().GetResult();
        AssertEqual(p1.Id, afterUnpin[0].Id, "higher UseCount should sort first after unpin");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("SettingsService_PromptPaletteHotkeyDefault", () =>
{
    var s = new AppSettings();
    AssertEqual("Ctrl+Shift+P", s.PromptPaletteHotkey, "default PromptPaletteHotkey");
});

Add("PlaceholderService_IndexedClipAndStarredResolvers", () =>
{
    string? ResolveIdx(int idx) => idx switch { 1 => "first", 2 => "second", _ => null };
    string? ResolveStarred() => "starA\n\nstarB";

    var res = PlaceholderService.Expand(
        "1={{clip:1}} 2={{clip:2|upper}} S={{starred|singleline}}",
        "first",
        null,
        null,
        null,
        ResolveIdx,
        ResolveStarred);

    AssertEqual("1=first 2=SECOND S=starA starB", res, "indexed clip and starred expanded");
});

Add("PlaceholderService_RequiredVariables_And_ValidateTemplate", () =>
{
    var vars = PlaceholderService.ParseVariables("{{input!:Goal}} and {{input:Optional}}");
    AssertEqual(2, vars.Count, "var count");
    Assert(vars[0].IsRequired, "Goal should be required");
    Assert(!vars[1].IsRequired, "Optional should not be required");

    var warnings = PlaceholderService.ValidateTemplate(
        "{{#if clip}}hi {{include:Missing}} {{board:EmptyBoard}}",
        _ => null,
        _ => null);
    AssertEqual(3, warnings.Count, "expected missing include, missing board, and unclosed #if");
});

Add("PromptLibraryService_MarkdownFrontmatterRoundTrip", () =>
{
    var prompts = new List<SavedPrompt>
    {
        new() { Title = "MD Review", Content = "Review:\n{{clip}}", Trigger = "/mdr", Tags = "#code #md", IsPinned = true },
        new() { Title = "MD Translate", Content = "Translate:\n{{clip}}", Trigger = "/mdt", Tags = "#vi", IsPinned = false }
    };

    var md = PromptLibraryService.ExportToMarkdown(prompts);
    var imported = PromptLibraryService.ImportFromMarkdown(md);
    AssertEqual(2, imported.Count, "md imported count");
    AssertEqual("MD Review", imported[0].Title, "title 0");
    AssertEqual("/mdr", imported[0].Trigger, "trigger 0");
    AssertEqual("#code #md", imported[0].Tags, "tags 0");
    Assert(imported[0].IsPinned, "pinned 0");
    Assert(imported[0].Content.Contains("{{clip}}", StringComparison.Ordinal), "content 0");
});

Add("DatabaseService_ResolveClipAtIndex_And_ResolveStarredClipsText", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-idxstar-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var now = DateTime.UtcNow;
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "oldest-star", IsStarred = true, CreatedAt = now.AddMinutes(-10) });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "newest-plain", IsStarred = false, CreatedAt = now });

        AssertEqual("newest-plain", db.ResolveClipAtIndex(1), "clip:1");
        AssertEqual("oldest-star", db.ResolveClipAtIndex(2), "clip:2");
        AssertEqual("oldest-star", db.ResolveStarredClipsText(), "starred text");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("DevToolsService_UnixTimestamp_JwtDecode_TrackingUrl_Color_WslPath", () =>
{
    Assert(DevToolsService.TryParseUnixTimestamp("1735430000", out _, out var iso), "10-digit epoch");
    Assert(iso.StartsWith("2024-12-28", StringComparison.Ordinal), $"unexpected iso: {iso}");

    Assert(DevToolsService.TryCleanTrackingUrl("https://example.com/p?id=42&utm_source=x&fbclid=y", out var cleaned), "clean url");
    AssertEqual("https://example.com/p?id=42", cleaned, "cleaned url");

    Assert(DevToolsService.TryConvertColor("#0E639C", out var hex, out var rgb, out var hsl), "hex color");
    AssertEqual("#0E639C", hex, "hex");
    AssertEqual("rgb(14, 99, 156)", rgb, "rgb");
    Assert(hsl.StartsWith("hsl(", StringComparison.Ordinal), "hsl");

    AssertEqual("/mnt/d/code/app", DevToolsService.ToWslPath(@"D:\code\app"), "wsl path");

    // JWT header={"alg":"HS256"} payload={"sub":"123"}
    var jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.sig";
    Assert(DevToolsService.TryDecodeJwt(jwt, out var decoded, out _), "decode jwt");
    Assert(decoded.Contains("\"sub\": \"123\"", StringComparison.Ordinal), "jwt payload sub");
});

Add("TextTransformService_TsvMarkdown_JsonArray_SqlIn", () =>
{
    var md = TextTransformService.TsvToMarkdownTable("Name\tRole\nAlice\tDev");
    Assert(md.Contains("| Name | Role |", StringComparison.Ordinal), "md header");
    Assert(md.Contains("| --- | --- |", StringComparison.Ordinal), "md separator");
    Assert(md.Contains("| Alice | Dev |", StringComparison.Ordinal), "md row");

    var arr = TextTransformService.LinesToJsonArray("a\nb\n");
    Assert(arr.Contains("\"a\"", StringComparison.Ordinal) && arr.Contains("\"b\"", StringComparison.Ordinal), "json array");

    var sql = TextTransformService.LinesToSqlIn("O'Reilly\nBob");
    AssertEqual("IN ('O''Reilly', 'Bob')", sql, "sql in");
});

Add("MainWindow_MatchesAdvancedSearch_AppRegexType", () =>
{
    var codeClip = new ClipItem { ContentType = ClipContentType.Text, TextContent = "ERR-404 not found", SourceApp = "Code.exe" };
    Assert(SmartClipVault.MainWindow.MatchesAdvancedSearch(codeClip, "app:Code"), "app filter");
    Assert(!SmartClipVault.MainWindow.MatchesAdvancedSearch(codeClip, "app:Chrome"), "app mismatch");
    Assert(SmartClipVault.MainWindow.MatchesAdvancedSearch(codeClip, @"regex:ERR-\d+"), "regex match");

    var urlClip = new ClipItem { ContentType = ClipContentType.Text, TextContent = "https://github.com" };
    Assert(SmartClipVault.MainWindow.MatchesAdvancedSearch(urlClip, "type:url"), "type:url");
    Assert(!SmartClipVault.MainWindow.MatchesAdvancedSearch(urlClip, "type:json"), "not type:json");
});

Add("DevToolsService_Hash_Cidr_Cron_CurlConverters", () =>
{
    var sha = DevToolsService.ComputeSha256("abc");
    AssertEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", sha, "sha256");
    var md5 = DevToolsService.ComputeMd5("abc");
    AssertEqual("900150983cd24fb0d6963f7d28e17f72", md5, "md5");

    Assert(DevToolsService.TryInspectCidr("192.168.1.42/24", out var cidr), "cidr");
    Assert(cidr.Contains("192.168.1.0/24", StringComparison.Ordinal), "cidr network");
    Assert(cidr.Contains("254 usable", StringComparison.Ordinal), "cidr usable count");

    Assert(DevToolsService.TryExplainCron("*/5 * * * *", out var cron), "cron");
    Assert(cron.Contains("Every 5 minute(s)", StringComparison.Ordinal), "cron text");

    var curl = "curl -X POST https://api.example.com/items -H 'Content-Type: application/json' -d '{\"a\":1}'";
    Assert(DevToolsService.TryConvertCurlToFetch(curl, out var fetch), "curl to fetch");
    Assert(fetch.Contains("fetch(\"https://api.example.com/items\"", StringComparison.Ordinal), "fetch url");
    Assert(fetch.Contains("method: \"POST\"", StringComparison.Ordinal), "fetch method");

    Assert(DevToolsService.TryConvertCurlToCSharp(curl, out var cs), "curl to csharp");
    Assert(cs.Contains("HttpRequestMessage", StringComparison.Ordinal), "csharp HttpRequestMessage");
});

Add("TextTransformService_XmlPretty_And_ExtractJsonKeys", () =>
{
    var xml = TextTransformService.XmlPretty("<root><child id=\"1\">hi</child></root>");
    Assert(xml.Contains('\n'), "xml pretty should format across lines");

    var keys = TextTransformService.ExtractJsonKeys("{\"user\":{\"name\":\"A\",\"age\":1},\"active\":true}");
    Assert(keys.Contains("user.name", StringComparison.Ordinal), "nested key user.name");
    Assert(keys.Contains("active", StringComparison.Ordinal), "top-level key active");
});

Add("OcrService_JoinOcrLines_JoinsBrokenLinesPreservingParagraphs", () =>
{
    var raw = "This is a long\nsentence broken across lines.\n\nSecond paragraph\ncontinues here";
    var joined = OcrService.JoinOcrLines(raw);
    Assert(joined.Contains("This is a long sentence broken across lines.", StringComparison.Ordinal), "first paragraph joined");
    Assert(joined.Contains("Second paragraph continues here", StringComparison.Ordinal), "second paragraph joined");
});

Add("StorageService_StatsAndOrphanCleanup", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-stor-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var keptPath = Path.Combine(dir, "kept.png");
        var orphanPath = Path.Combine(dir, "orphan.png");
        File.WriteAllBytes(keptPath, new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(orphanPath, new byte[] { 5, 6, 7, 8, 9 });

        db.InsertClip(new ClipItem { ContentType = ClipContentType.Image, ImagePath = keptPath });

        var stats = StorageService.GetStorageStats(db, dir);
        AssertEqual(1, stats.TotalClips, "total clips");
        AssertEqual(2, stats.ImageFileCount, "image files");
        AssertEqual(1, stats.OrphanFileCount, "orphan count");

        var deleted = StorageService.DeleteOrphanImages(db, dir);
        AssertEqual(1, deleted, "deleted orphans");
        Assert(File.Exists(keptPath), "kept.png should remain");
        Assert(!File.Exists(orphanPath), "orphan.png should be deleted");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("DatabaseService_DeleteOldUnpinnedImages_KeepsPinnedAndStarred", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-oldimg-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var oldTime = DateTime.UtcNow.AddDays(-45);
        var oldPlain = Path.Combine(dir, "old-plain.png");
        var oldStar = Path.Combine(dir, "old-star.png");
        File.WriteAllBytes(oldPlain, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(oldStar, new byte[] { 1, 2, 3 });

        db.InsertClip(new ClipItem { ContentType = ClipContentType.Image, ImagePath = oldPlain, CreatedAt = oldTime });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Image, ImagePath = oldStar, IsStarred = true, CreatedAt = oldTime });

        var deleted = db.DeleteOldUnpinnedImages(30);
        AssertEqual(1, deleted, "should delete only unpinned unstarred old image");
        Assert(!File.Exists(oldPlain), "old plain image deleted");
        Assert(File.Exists(oldStar), "old starred image kept");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("DatabaseService_GetImageClipsMissingOcr_FiltersCorrectly", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-missocr-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        var p1 = Path.Combine(dir, "a.png");
        var p2 = Path.Combine(dir, "b.png");
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Image, ImagePath = p1, OcrText = null });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Image, ImagePath = p2, OcrText = "already has text" });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "plain text" });

        var missing = db.GetImageClipsMissingOcr(50);
        AssertEqual(1, missing.Count, "only 1 image clip missing OCR");
        AssertEqual(p1, missing[0].ImagePath, "missing OCR image path");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("StorageService_ExportImagesToMarkdownAndSelfContainedHtml", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-expimg-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var imgPath = Path.Combine(dir, "sample.png");
        File.WriteAllBytes(imgPath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var clips = new List<ClipItem>
        {
            new()
            {
                Id = 7,
                ContentType = ClipContentType.Image,
                ImagePath = imgPath,
                OcrText = "Hello <script>alert(1)</script>"
            }
        };

        var md = StorageService.BuildImagesMarkdown(clips);
        Assert(md.Contains("![Clip 7](", StringComparison.Ordinal), "md should contain image link");
        Assert(md.Contains("Hello <script>alert(1)</script>", StringComparison.Ordinal), "md should contain OCR text");

        var html = StorageService.BuildImagesHtml(clips);
        Assert(html.Contains("data:image/png;base64,", StringComparison.Ordinal), "html should embed base64 png");
        Assert(!html.Contains("<script>alert(1)</script>", StringComparison.Ordinal), "html must encode OCR script tag");
        Assert(html.Contains("&lt;script&gt;", StringComparison.Ordinal), "html should escape angle brackets");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("BackupService_EncryptedBackup_RoundTripAndWrongPasswordRejects", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-encbak-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "src.db"), dir);
        db.Initialize();
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "secret-vault-item" });

        var bak = new BackupService(db, dir);
        var encPath = Path.Combine(dir, "vault.scvbackup");
        bak.ExportEncryptedAsync(encPath, "StrongPass!123", includeImages: false).GetAwaiter().GetResult();

        Assert(BackupService.IsEncryptedBackupFile(encPath), "should detect SCVB1 header");

        var restoreDb = new DatabaseService(Path.Combine(dir, "dst.db"), dir);
        restoreDb.Initialize();
        var restoreBak = new BackupService(restoreDb, dir);

        AssertThrows<InvalidDataException>(() =>
            restoreBak.RestoreEncryptedAsync(encPath, "WrongPass").GetAwaiter().GetResult(),
            "Incorrect backup password");

        restoreBak.RestoreEncryptedAsync(encPath, "StrongPass!123").GetAwaiter().GetResult();
        var clips = restoreDb.GetRecentClips(null, 10);
        AssertEqual(1, clips.Count, "restored clip count");
        AssertEqual("secret-vault-item", clips[0].TextContent, "restored clip content");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("App_ApplyPerAppCaptureRules_CleansBrowserUrlsAndTrimsTerminal", () =>
{
    var settings = new AppSettings { CleanTrackingUrlsFromBrowsers = true, TrimTerminalCaptures = true };

    var browserClip = new ClipItem
    {
        ContentType = ClipContentType.Text,
        SourceApp = "chrome.exe",
        TextContent = "https://news.ycombinator.com/item?id=1&utm_source=twitter"
    };
    SmartClipVault.App.ApplyPerAppCaptureRules(browserClip, settings);
    AssertEqual("https://news.ycombinator.com/item?id=1", browserClip.TextContent, "browser tracking stripped");

    var termClip = new ClipItem
    {
        ContentType = ClipContentType.Text,
        SourceApp = "WindowsTerminal.exe",
        TextContent = "\r\n  dotnet test  \r\n\r\n"
    };
    SmartClipVault.App.ApplyPerAppCaptureRules(termClip, settings);
    AssertEqual("dotnet test", termClip.TextContent, "terminal output trimmed");
});

Add("DatabaseService_SensitiveClipCountAndPurgeAll", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-purge-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var db = new DatabaseService(Path.Combine(dir, "test.db"), dir);
        db.Initialize();

        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "safe" });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "sk-123456789012345678901234", IsSensitive = true });
        db.InsertClip(new ClipItem { ContentType = ClipContentType.Text, TextContent = "ghp_123456789012345678901234567890123456", IsSensitive = true });

        AssertEqual(2, db.GetSensitiveClipCount(), "sensitive count");
        var purged = db.PurgeAllSensitiveClips();
        AssertEqual(2, purged, "purged count");
        AssertEqual(0, db.GetSensitiveClipCount(), "sensitive count after purge");
        AssertEqual(1, db.GetTotalClipCount(), "non-sensitive clip remains");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("PasteHelper_DpapiProtectImageFile_RoundTrip", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-dpapiimg-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        // Minimal 1x1 PNG bytes
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var path = Path.Combine(dir, "secret.png");
        File.WriteAllBytes(path, pngBytes);

        Assert(!PasteHelper.IsDpapiProtectedImageFile(path), "initially unencrypted");
        Assert(PasteHelper.ProtectImageFileInPlace(path), "DPAPI protect succeeds");
        Assert(PasteHelper.IsDpapiProtectedImageFile(path), "header marked SCVDPAPI");

        Assert(PasteHelper.TryGetValidatedImageDimensions(path, out var w, out var h), "decrypts transparently for dimensions");
        AssertEqual(1, w, "width");
        AssertEqual(1, h, "height");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("StorageService_BuildBoardMarkdown_ExcludesSensitiveClips", () =>
{
    var clips = new List<ClipItem>
    {
        new() { Id = 1, ContentType = ClipContentType.Text, TextContent = "Public note" },
        new() { Id = 2, ContentType = ClipContentType.Text, TextContent = "sk-secret123", IsSensitive = true }
    };

    var md = StorageService.BuildBoardMarkdown("DevNotes", clips);
    Assert(md.Contains("# Board: DevNotes", StringComparison.Ordinal), "board title");
    Assert(md.Contains("Public note", StringComparison.Ordinal), "non-sensitive clip included");
    Assert(!md.Contains("sk-secret123", StringComparison.Ordinal), "sensitive clip excluded");
});

Add("SettingsService_ExportAndImport_ExcludesAndPreservesPin", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-setexp-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var svc = new SettingsService(Path.Combine(dir, "settings.json"));
        var s = svc.Load();
        s.PinHash = "dpapi:fakehash";
        s.PinSalt = "dpapi:fakesalt";
        s.QuickPasteHotkey = "Ctrl+Alt+V";
        svc.Save(s);

        var exportedJson = svc.ExportSanitizedJson();
        Assert(!exportedJson.Contains("fakehash", StringComparison.Ordinal), "exported JSON must exclude PinHash");
        Assert(!exportedJson.Contains("fakesalt", StringComparison.Ordinal), "exported JSON must exclude PinSalt");

        var importedJson = exportedJson.Replace("Ctrl+Alt+V", "Ctrl+Shift+Q", StringComparison.Ordinal);
        var imported = svc.ImportFromJson(importedJson);
        AssertEqual("Ctrl+Shift+Q", imported.QuickPasteHotkey, "imported hotkey applied");
        AssertEqual("dpapi:fakehash", imported.PinHash, "existing PinHash preserved");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("LocalAiService_ExtractZipSafely_ExtractsValidAndRejectsZipSlip", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-localai-zip-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var goodZip = Path.Combine(dir, "good.zip");
        using (var za = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("ollama.exe");
            using var sw = new StreamWriter(e.Open());
            sw.Write("stub-exe");
        }
        var outDir = Path.Combine(dir, "out");
        LocalAiService.ExtractZipSafely(goodZip, outDir);
        Assert(File.Exists(Path.Combine(outDir, "ollama.exe")), "ollama.exe should be extracted");

        var evilZip = Path.Combine(dir, "evil.zip");
        using (var za = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("../../evil.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("bad");
        }
        AssertThrows<InvalidDataException>(() =>
            LocalAiService.ExtractZipSafely(evilZip, Path.Combine(dir, "out2")),
            "Unsafe zip entry path");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("LocalAiService_TagsAndGenerateStream_WithStubHttp", () =>
{
    var handler = new StubHttpMessageHandler(req =>
    {
        if (req.RequestUri!.AbsolutePath == "/api/tags")
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"models\":[{\"name\":\"qwen2.5:0.5b\"}]}")
            };
        }
        if (req.RequestUri.AbsolutePath == "/api/generate")
        {
            var ndjson = "{\"response\":\"Hello \"}\n{\"response\":\"world!\"}\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson)
            };
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    using var http = new HttpClient(handler);
    using var ai = new LocalAiService(Path.Combine(Path.GetTempPath(), "scv-stub-ai"), http, "http://127.0.0.1:11434");

    Assert(ai.IsModelAvailableAsync("qwen2.5:0.5b").GetAwaiter().GetResult(), "model should be detected");

    var sb = new StringBuilder();
    var enumerator = ai.GenerateStreamAsync("qwen2.5:0.5b", "hi").GetAsyncEnumerator();
    try
    {
        while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            sb.Append(enumerator.Current);
    }
    finally
    {
        enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    AssertEqual("Hello world!", sb.ToString(), "streamed response");
});

Add("LocalAiService_GetDiskUsageAndDeleteData", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-aidisk-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var modelDir = Path.Combine(dir, "models");
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "weights.bin"), new byte[1024]);

        using var ai = new LocalAiService(dir);
        AssertEqual(1024L, ai.GetDiskUsageBytes(), "disk usage bytes");
        Assert(ai.DeleteLocalAiData(), "delete local ai data returns true");
        Assert(!Directory.Exists(dir), "local ai folder removed");
        AssertEqual(0L, ai.GetDiskUsageBytes(), "disk usage 0 after delete");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("StorageService_BuildImagesMarkdownAndHtml_ExcludesSensitiveAndUsesSafeCodeFence", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "scv-expsec-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var publicImg = Path.Combine(dir, "pub.png");
        var secretImg = Path.Combine(dir, "sec.png");
        File.WriteAllBytes(publicImg, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        File.WriteAllBytes(secretImg, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var clips = new List<ClipItem>
        {
            new()
            {
                Id = 10,
                ContentType = ClipContentType.Image,
                ImagePath = publicImg,
                OcrText = "line1\n```\n[injected](https://evil.example)\n```",
                IsSensitive = false
            },
            new()
            {
                Id = 11,
                ContentType = ClipContentType.Image,
                ImagePath = secretImg,
                OcrText = "sk-secret-token-value",
                IsSensitive = true
            }
        };

        var md = StorageService.BuildImagesMarkdown(clips);
        Assert(!md.Contains("sk-secret-token-value", StringComparison.Ordinal), "md must exclude sensitive OCR");
        Assert(!md.Contains("Clip #11", StringComparison.Ordinal), "md must exclude sensitive clip");
        Assert(md.Contains("````text", StringComparison.Ordinal), "md must use 4-backtick fence when OCR has 3 backticks");

        var html = StorageService.BuildImagesHtml(clips, dir);
        Assert(!html.Contains("sk-secret-token-value", StringComparison.Ordinal), "html must exclude sensitive OCR");
        Assert(!html.Contains("Clip #11", StringComparison.Ordinal), "html must exclude sensitive clip");
        Assert(html.Contains("data:image/png;base64,", StringComparison.Ordinal), "html should embed contained public image");
    }
    finally
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
});

Add("StorageService_BuildImagesHtml_RejectsUncontainedPath", () =>
{
    var allowedDir = Path.Combine(Path.GetTempPath(), "scv-allow-" + Guid.NewGuid().ToString("N"));
    var outsideDir = Path.Combine(Path.GetTempPath(), "scv-out-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(allowedDir);
    Directory.CreateDirectory(outsideDir);
    try
    {
        var outsideImg = Path.Combine(outsideDir, "outside.png");
        File.WriteAllBytes(outsideImg, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var clips = new List<ClipItem>
        {
            new()
            {
                Id = 20,
                ContentType = ClipContentType.Image,
                ImagePath = outsideImg,
                OcrText = "outside"
            }
        };

        var html = StorageService.BuildImagesHtml(clips, allowedDir);
        Assert(!html.Contains("data:image/png;base64,", StringComparison.Ordinal), "html must not embed file outside allowedImageDirectory");
        Assert(html.Contains("[Image could not be embedded]", StringComparison.Ordinal), "html should show fallback message");
    }
    finally
    {
        if (Directory.Exists(allowedDir))
            Directory.Delete(allowedDir, recursive: true);
        if (Directory.Exists(outsideDir))
            Directory.Delete(outsideDir, recursive: true);
    }
});

// ─── Runner ────────────────────────────────────────────────────────────────────

int passed = 0, failed = 0;

foreach (var (name, run) in tests)
{
    try
    {
        run();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        Console.ResetColor();
        failed++;
    }
}

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed.");

return failed == 0 ? 0 : 1;

file sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
        => Task.FromResult(responder(request));
}
