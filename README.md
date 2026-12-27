# DeviantArt Notifier

A small Windows tray app that checks DeviantArt's documented Messages Feed, Feedback (`/messages/feedback` comments/replies/activity), and Mentions (`/messages/mentions`) endpoints every 15 minutes by default. It shows a Windows alert for each enabled-type item the API marks `is_new: true` on every check.
Built in lieu of email notifications for comment replies or mentions.

## Usage

The intended sign-in flow is:

1. Open DeviantArt Notifier; the welcome screen appears when you are not connected.
2. Click **Connect to DeviantArt**, then sign in and approve the app’s requested access in your browser.
3. The app switches to your activity dashboard after connection.

In **Settings**, choose whether to monitor automatically (on by default), launch at Windows sign-in (on by default), change the check interval (15 minutes by default), choose which API-discovered types may trigger Windows alerts, reconnect, or disconnect.
On later launches, a saved authorization opens the dashboard and resumes monitoring if that setting remains enabled. Use **Refresh** for a manual check. Every enabled-type item with `is_new: true` is alerted again on each check; items with `is_new: false` do not alert. The app uses the feed's `is_new` field as the sole repeat-alert signal. The default polling interval is 15 minutes. Click a Windows alert to open its HTTPS DeviantArt link to view it within the site. If DeviantArt rejects the saved authorization and refresh cannot restore it, the app shows a Windows alert on each failed check. Clicking this alert opens Settings so you can reconnect.

**Settings → Alert types** provides options for documented feedback categories (comments, replies, activity) and mentions; incoming API type names are matched to those categories, and other returned types get their own option, enabled by default.

The app requests DeviantArt's documented `message` scope to read the Messages Feed, feedback, and mentions endpoints.

## Developer preview.

This repository is an early prototype. Its desktop OAuth flow uses a **Public** client and PKCE (S256); it does not ask users for a Client Secret. The documented Messages Feed endpoint and `message` permission have been verified live. Feedback and mentions endpoints are also included based on the API reference documentation. Their documented pagination is implemented: cursor-based feed pages and offset-based feedback/mentions pages (50 records per page).

Please do not rely on this preview for important notifications.

## License

The application source code is provided under the [PolyForm Noncommercial License 1.0.0](https://polyformproject.org/licenses/noncommercial/1.0.0); see `LICENSE`. The license notice is `Copyright (c) 2026 nascentt`.

DeviantArt names and logo/wordmark assets in `Assets/` are third-party branding and are not licensed for reuse by this project license. Their inclusion does not grant rights to use DeviantArt marks; seek permission from the respective rights holder for other uses.

## Install Windows release

Download and extract the `win-x64` release archive to a folder you can keep in place, then run `DeviantArtNotifier.exe`. This package is self-contained for 64-bit Windows and does not require a separate .NET installation. Keep the included `Assets` folder beside the executable. On first launch, connect to DeviantArt and approve the requested `message` permission. Windows may show a warning because preview builds are not code-signed. If launch-at-sign-in is enabled, the Startup shortcut points to this folder; if you move it later, turn that option off and back on in Settings to update the shortcut.

## Build the app

Prerequisite: .NET 10 SDK on Windows.

From this project directory:

```powershell
dotnet build .\DeviantArtNotifier.csproj -c Release -o .\.work\build
.\.work\build\DeviantArtNotifier.exe
```

The preview uses the developer-owned public Client ID and the loopback redirect `http://127.0.0.1:43821/callback/`. The redirect must match the DeviantArt app registration exactly. Generated build output and temporary files under `.work/` are excluded from version control.

## Privacy and security

The app stores each user's OAuth tokens locally using Windows DPAPI and uses them only to read that user's notifications. The Public client has no Client Secret. Never send anyone an access token, refresh token, or settings file.

## Project status

- Windows C# / .NET 10 WinForms tray prototype.
- Prototype repeats Windows tray alerts every polling cycle for enabled types with `is_new: true`; `is_new: false` suppresses repeat alerts. Default interval is 15 minutes. Documented categories are preconfigured, and unknown returned types are added enabled.
- Public desktop OAuth uses PKCE (S256) and requests the official `message` scope. Polls `/messages/feed`, `/messages/feedback` for comments/replies/activity, and `/messages/mentions`, following documented cursor/offset pagination; only the feed endpoint and live comment/reply records have been verified against the user's account so far.
- Friendly summaries extract message text and artwork context from documented message shapes; real-world Windows notification delivery, refresh-token behavior, pagination, and broader event coverage still need verification.
- The app icon uses the DeviantArt green mark cropped from the logo image embedded in DeviantArt's developer documentation; the full official wordmark source is retained in `Assets/DeviantArtOfficialWordmark.png`.
