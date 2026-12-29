# Tổng Quan Kiến Trúc SmartClipVault

**SmartClipVault** là ứng dụng Windows 11 (WPF / .NET 10) chạy 100% offline, lưu dữ liệu cục bộ bằng SQLite.

---

## Cấu trúc thư mục & File lõi

| Thành phần | File đảm nhận | Vai trò chính |
| :--- | :--- | :--- |
| **Khởi động & Điều phối** | `App.xaml`, `App.xaml.cs` | Khởi tạo SQLite, ClipboardMonitor, OcrService, BackupService, LocalAiService, Global Hotkeys, Tray Icon, Incognito, Clipboard Auto-Clear, Weekly Auto-Backup |
| **Cửa sổ chính** | `MainWindow.xaml`, `MainWindow.xaml.cs` | Giao diện 2 cột (Lịch sử Clipboard & Boards/Prompt Vault), Welcome Card, Autocomplete `{{`, Preview Pane, Special Ops, tìm kiếm nâng cao |
| **Cơ sở dữ liệu** | `Data/DatabaseService.cs` | Quản lý bảng `clips`, `boards`, `saved_prompts`, `saved_prompt_versions`; mã hóa DPAPI cho clip nhạy cảm; truy vấn & dọn dẹp |
| **Models dữ liệu** | `Models/ClipItem.cs` | Cấu trúc 1 clip (Text/Image/Files, `OcrText`, `IsSensitive`, `IsStarred`, `PinBoardId`, `SourceApp`) |
| | `Models/BoardItem.cs` | Cấu trúc 1 Board ghim clip |
| | `Models/SavedPrompt.cs` | Cấu trúc 1 Prompt đã lưu (`Title`, `Content`, `Trigger`, `Tags`, `IsPinned`, `UseCount`) |
| | `Models/SavedPromptVersion.cs` | Snapshot phiên bản cũ của `SavedPrompt` |
| | `Models/AppSettings.cs` | Toàn bộ cấu hình người dùng (Hotkeys, Security, OCR, Storage, LocalAI) |
| **Đa ngôn ngữ (EN/VI)** | `Services/LocalizationService.cs`, `Resources/Strings.en.xaml`, `Resources/Strings.vi.xaml` | Chuyển đổi ngôn ngữ Anh / Việt động trên toàn giao diện |
| **Kiểm thử tự động** | `SelfTest/Program.cs`, `SelfTest/SelfTest.csproj` | Bộ 110 unit/integration test kiểm tra toàn bộ service & DB |
| **Đóng gói & Release** | `SmartClipVault.csproj`, `build-release.ps1`, `Services/UpdateService.cs` | Build/Publish single-file `.exe`, nén `.zip` + `.sha256`, tự động cập nhật có kiểm tra SHA-256 |

---

## Danh mục tài liệu chi tiết theo nhóm

1. [01-prompt-vault-va-local-ai.md](01-prompt-vault-va-local-ai.md) — Prompt Vault, Biến động & Local AI (Ollama)
2. [02-dev-tools-va-tim-kiem.md](02-dev-tools-va-tim-kiem.md) — Công cụ Dev, Tìm kiếm nâng cao, Diff/Dedupe & Playbook
3. [03-ocr-anh-va-luu-tru.md](03-ocr-anh-va-luu-tru.md) — Offline OCR, Screen Snip, Lightbox Crop/Redact & Lưu trữ
4. [04-bao-mat-va-dong-goi.md](04-bao-mat-va-dong-goi.md) — Bảo mật, Quyền riêng tư, Cài đặt & Đóng gói
5. [05-ban-do-toan-bo-file.md](05-ban-do-toan-bo-file.md) — Bản đồ liệt kê 100% file trong toàn bộ project
