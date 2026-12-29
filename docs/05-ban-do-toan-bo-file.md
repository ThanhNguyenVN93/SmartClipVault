# Bản Đồ Toàn Bộ File Trong Project

Tài liệu này liệt kê **100% các file mã nguồn, giao diện, cấu hình, tài nguyên và kiểm thử** trong `SmartClipVault`.

---

## 1. Thư mục gốc & Cấu hình Build / CI

| File | Chức năng |
| :--- | :--- |
| `SmartClipVault.csproj` | File project .NET 10 WPF (`net10.0-windows10.0.19041.0`), khai báo NuGet (`Hardcodet.NotifyIcon.Wpf`, `Microsoft.Data.Sqlite`) |
| `App.xaml`, `App.xaml.cs` | Entry point ứng dụng, single-instance, Tray Icon, điều phối tất cả service, Global Hotkeys, Incognito, Clipboard Auto-Clear, Weekly Auto-Backup, Local AI lifecycle |
| `MainWindow.xaml`, `MainWindow.xaml.cs` | Cửa sổ chính 2 cột (Clipboard History + Boards + AI Prompt Templates), Welcome Card, Privacy Overlay, Lock Overlay, Preview Pane Dev Inspector, Special Ops, Search Prefixes |
| `AssemblyInfo.cs` | Metadata assembly & cấu hình theme resource WPF |
| `build-release.ps1` | Script PowerShell tự động chạy `SelfTest` → `dotnet publish` → nén `.zip` → tạo `.sha256` |
| `.github/workflows/release.yml` | GitHub Actions workflow tự động build, test và phát hành Release |
| `.gitignore` | Quy tắc loại trừ `bin/`, `obj/`, `publish/`, `publish-allinone/`, `release/` khỏi Git |
| `README.md` | Tài liệu giới thiệu, danh sách tính năng, phím tắt và hướng dẫn build |
| `01-pastebar-research.md`, `02-roadmap-and-prompts.md` | Tài liệu nghiên cứu & lộ trình thiết kế ban đầu |

---

## 2. `Models/` (5 files)

| File | Chức năng |
| :--- | :--- |
| `Models/ClipItem.cs` | Model một mục clipboard (`Text`, `Image`, `Files`, `OcrText`, `IsSensitive`, `IsStarred`, `PinBoardId`, `SourceApp`) |
| `Models/BoardItem.cs` | Model một Board ghim clip |
| `Models/SavedPrompt.cs` | Model một Prompt đã lưu (`Title`, `Content`, `Trigger`, `Tags`, `IsPinned`, `UseCount`, `UpdatedAt`) |
| `Models/SavedPromptVersion.cs` | Model một phiên bản lịch sử của `SavedPrompt` |
| `Models/AppSettings.cs` | Toàn bộ cài đặt ứng dụng (Hotkeys, Security, OCR, Storage, LocalAI, Per-App Rules, Privacy Screen) |

---

## 3. `Data/` (1 file)

| File | Chức năng |
| :--- | :--- |
| `Data/DatabaseService.cs` | Quản lý SQLite (`clips`, `boards`, `saved_prompts`, `saved_prompt_versions`), DPAPI cho clip nhạy cảm, dọn dẹp ảnh cũ, bump clip trùng, truy vấn `clip:N`/`starred`/`board:` |

---

## 4. `Services/` (18 files)

| File | Chức năng |
| :--- | :--- |
| `Services/ClipboardMonitorService.cs` | Lắng nghe clipboard Windows (`AddClipboardFormatListener`), chống lặp, lọc app loại trừ, downscale ảnh (`MaxImageWidth`), lưu PNG |
| `Services/PasteHelper.cs` | Dán text/ảnh vào cửa sổ đích (`SendInput`), validate đường dẫn ảnh an toàn, mã hóa/giải mã ảnh nhạy cảm bằng DPAPI (`SCVDPAPI`) |
| `Services/GlobalHotkeyService.cs` | Đăng ký & lắng nghe Global Hotkey Win32 (`RegisterHotKey`) cho QuickPaste, Prompt Palette, OCR Snip, Main Window |
| `Services/PlaceholderService.cs` | Engine Prompt Vault: `{{clip}}`, `{{clip:N}}`, `{{starred}}`, `{{last_output}}`, `{{input:...}}`, `{{input!:...}}`, `{{multiline:...}}`, `{{select:...}}`, `{{include:...}}`, `{{board:...}}`, `{{#if}}`, pipe filters, `ValidateTemplate` |
| `Services/PromptMemoryService.cs` | Lưu/tải giá trị biến nhập gần nhất (`prompt-vars.json`) và Variable Profiles (`prompt-profiles.json`) |
| `Services/PromptLibraryService.cs` | Import/Export bộ `SavedPrompt` dạng `.json` và `.md` (YAML Frontmatter) |
| `Services/LocalAiService.cs` | Quản lý Ollama & model cô lập trong `%LocalAppData%\SmartClipVault\local-ai\`, giải nén an toàn, `/api/tags`, `/api/pull`, `/api/generate` streaming, đo/xóa dung lượng |
| `Services/OcrService.cs` | Hàng đợi `Windows.Media.Ocr` chạy ngầm, `RecognizePngBytesAsync` cho Screen Snip, `JoinOcrLines` gộp dòng, tự mã hóa DPAPI nếu phát hiện secret trong ảnh |
| `Services/SecretDetector.cs` | Nhận diện secret/API key/JWT/PEM/connection string/từ khóa tùy chỉnh và che bằng `Redact()` |
| `Services/DevToolsService.cs` | Decode JWT, Epoch→ISO8601, Clean Tracking URL, Windows→WSL path, Color HEX/RGB/HSL, Hash SHA-256/MD5, IPv4/CIDR Subnet, Cron Explainer, cURL→fetch/C# |
| `Services/TextTransformService.cs` | Biến đổi text: Upper/Lower/Camel/Snake, JSON Pretty/Minify, Base64, URL Encode/Decode, TrimDedupe, TSV→Markdown, Lines→JSON/SQL, XML Pretty, Extract JSON Keys |
| `Services/ClipDiffService.cs` | So sánh LCS diff từng dòng, tính `%` tương đồng (Sørensen–Dice), tìm cặp gần giống (`≥85%`), tìm bản trùng để xóa, gộp nhiều clip |
| `Services/QrCodeService.cs` | Tạo mã QR từ nội dung text |
| `Services/StorageService.cs` | Thống kê dung lượng ảnh, xóa ảnh mồ côi, export Ảnh+OCR ra `.html` (Base64) / `.md`, export Board ra `.md` |
| `Services/BackupService.cs` | Sao lưu/khôi phục `.zip` (chống Zip-Slip, Zip-Bomb, symlink) và `.scvbackup` mã hóa PBKDF2-SHA256 + AES-256-GCM |
| `Services/SettingsService.cs` | Lưu/tải `settings.json` nguyên tử, hash/verify PIN (PBKDF2 + DPAPI), cấu hình Auto-Start, Export/Import settings |
| `Services/LocalizationService.cs` | Chuyển đổi ResourceDictionary song ngữ EN/VI |
| `Services/UpdateService.cs` | Kiểm tra GitHub Release, tải và xác thực SHA-256, áp dụng cập nhật an toàn |

---

## 5. `Views/` (12 cặp XAML + CS = 24 files)

| File | Chức năng |
| :--- | :--- |
| `Views/QuickPasteWindow.xaml(.cs)` | Popup dán nhanh (`Ctrl+Shift+V`) và Prompt Palette (`Ctrl+Shift+P`) |
| `Views/PromptVariablesWindow.xaml(.cs)` | Form điền biến động, Profile, Live Preview, Token Budget, Safe Redact, Apply & Chain, Ask Local AI |
| `Views/PromptManagerWindow.xaml(.cs)` | Quản lý tập trung `SavedPrompt` (tìm, sửa, nhân bản, ghim, xóa, xóa prompt chưa dùng) |
| `Views/LocalAiWindow.xaml(.cs)` | Cửa sổ xin phép tải Ollama/model lần đầu, tiến trình tải và stream kết quả AI offline |
| `Views/ClipDiffWindow.xaml(.cs)` | Cửa sổ so sánh 2 clip, xem % tương đồng, gộp hoặc xóa bản trùng |
| `Views/ScreenSnipWindow.xaml(.cs)` | Overlay chụp vùng màn hình 3-trong-1 (`1: OCR`, `2: Image`, `3: Pin Note`, `⏱ 3s Delay`) |
| `Views/ImageLightboxWindow.xaml(.cs)` | Xem ảnh lớn (`Ctrl+Wheel` zoom), Redact ô đen, Crop ảnh, Save to Vault, Copy Image |
| `Views/StickyNoteWindow.xaml(.cs)` | Cửa sổ ghi chú nổi luôn trên cùng cho text hoặc ảnh |
| `Views/SequenceHudWindow.xaml(.cs)` | Mini HUD góc màn hình hiển thị hàng đợi dán tuần tự (`Skip` / `✕`) |
| `Views/SettingsWindow.xaml(.cs)` | Cửa sổ cài đặt (General, Clipboard, Security, Backup & Updates, Storage, Export/Import Settings) |
| `Views/CheatSheetWindow.xaml(.cs)` | Bảng tra cứu phím tắt và cú pháp Prompt Vault (`F1`) |
| `Views/ToastWindow.xaml(.cs)` | Thông báo Toast nổi góc màn hình |

---

## 6. `Resources/`, `Assets/`, `SelfTest/`

| File | Chức năng |
| :--- | :--- |
| `Resources/Strings.en.xaml`, `Resources/Strings.vi.xaml` | Từ điển giao diện tiếng Anh & tiếng Việt |
| `Assets/app.ico`, `Assets/smartclipvault-cover.jpg` | Biểu tượng ứng dụng & ảnh bìa README |
| `SelfTest/SelfTest.csproj`, `SelfTest/Program.cs` | Bộ kiểm thử tự động 112 test cases |

---

## 7. `docs/` (6 files)

| File | Chức năng |
| :--- | :--- |
| `docs/00-tong-quan-kien-truc.md` | Tài liệu tổng quan kiến trúc ứng dụng |
| `docs/01-prompt-vault-va-local-ai.md` | Tài liệu chi tiết Prompt Vault & Local AI |
| `docs/02-dev-tools-va-tim-kiem.md` | Tài liệu chi tiết Dev Tools & tìm kiếm |
| `docs/03-ocr-anh-va-luu-tru.md` | Tài liệu chi tiết OCR, xử lý ảnh & lưu trữ |
| `docs/04-bao-mat-va-dong-goi.md` | Tài liệu chi tiết bảo mật & đóng gói phát hành |
| `docs/05-ban-do-toan-bo-file.md` | Bản đồ toàn bộ file trong project (file này) |
