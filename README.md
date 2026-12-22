# VersoPDF

A free, ad-free PDF reader for Windows 11, with tabs. It displays and edits documents with [pdf.js](https://github.com/mozilla/pdf.js) inside WebView2, and uses [qpdf](https://github.com/qpdf/qpdf) to rewrite files: on every save of a modified document, for flattening and for page operations.

A personal project, shared as is: English interface, no installer, unsigned executable.

## Features

- Every PDF opened from Explorer goes to a new tab of the running window, never to a second window.
- Reading: zoom, search, outline, thumbnails, links, printing, text selection (the pdf.js viewer).
- Annotations: free text, drawing, highlight, images, and comments on highlights, drawings and images; the comments of other programs are shown with their author, date and replies. A **Sign** button inserts a saved signature image in one click.
- PDF forms: fill in and save.
- **Flatten and save as…**: merges the annotations into the page content. The original file is never modified.
- Page organisation from the thumbnails: move, delete, copy, cut, paste and rotate pages, extract a selection to a new PDF, insert another PDF.
- Safe saving: a write never damages the original, and the app asks before closing a tab with unsaved changes. Deleted annotations leave no trace in the saved file (except in digitally signed or encrypted PDFs, which are saved incrementally to keep their signatures).
- A ribbon with every command, a search of tools (Alt+Q), and its size to choose (Ctrl+F1).
- Session restore, recent files, Ctrl+Shift+T to reopen a closed tab, Ctrl+Page Down and Ctrl+Page Up to change tabs. Window position and preferences are kept per PC, and the window always comes back on a visible screen.
- Dark "Graphite" theme for the whole interface. Pages stay white.
- A PDF opened from a mail (classic or new Outlook) is a temporary copy: Save asks where to keep it, starting in Documents.
- F5 reads the file again when another program changed it; unsaved changes are asked about first.

## Security design

- PDF content is parsed only by pdf.js, in the sandboxed WebView2 renderer process, and by qpdf, which rewrites every saved modified document (so that deleted content leaves no trace), flattens annotations and performs page operations. qpdf runs in a Job Object with memory, time and child-process limits. The host application never parses PDF content itself.
- PDF JavaScript is disabled, and the pdf.js scripting engine is not shipped.
- The page has no network access: every request is served by the host from the application folder and the open document.
- The bridge between the page and the host accepts only a closed set of validated messages.

The design, the security rules as implemented and the requirement list are in [ARCHITECTURE.md](ARCHITECTURE.md).

See [SECURITY.md](SECURITY.md) to report a vulnerability.

## Build

Requirements: Windows 11, the .NET SDK given in [global.json](global.json), and Windows PowerShell 5.1 (built in).

```powershell
./build.ps1 restore     # NuGet packages (locked), pdf.js and qpdf (downloaded, SHA-256 pinned in deps.json)
./build.ps1 build
./build.ps1 test        # unit and integration tests (downloads MuPDF's mutool, used as a test oracle only)
./build.ps1 test-e2e    # end-to-end tests: the published app driven through WebView2 (Playwright)
./build.ps1 package     # artifacts/VersoPDF-<version>.zip and its SHA-256
```

`package` fails if the shipped pdf.js, qpdf or .NET runtime has a known vulnerability (GitHub security advisories, Microsoft's .NET release metadata), and also when it cannot check (offline, rate limit) unless `-AllowUncheckedDependencies` is given.

The package is self-contained: the .NET runtime is included, and nothing needs to be installed on the target PC. WebView2 is part of Windows 11.

Before contributing, by hand or with a coding agent, read [AGENTS.md](AGENTS.md): it sets the rules on tests (an existing test is never edited to make a change pass) and the conventions.

## Install

```powershell
./update.ps1 VersoPDF-<version>.zip -Sha256 <hash printed by package> [-Target <folder>]
```

The default folder is `%USERPROFILE%\Apps\VersoPDF`. Installing needs no administrator rights and makes no registry change. An update deletes the old version once the new one is in place, and puts it back if anything fails before that; to return to an earlier version, check out its commit, run `./build.ps1 package` and install that zip. To make VersoPDF the PDF reader, use **Tools > Register as PDF reader** (per user, HKCU), then choose it in Windows Settings > Default apps.

## Third-party components

| Component | Use | License |
|---|---|---|
| [pdf.js](https://github.com/mozilla/pdf.js) | viewer and editor, shipped | Apache-2.0 |
| [qpdf](https://github.com/qpdf/qpdf) | rewriting saved documents, flattening, page operations, shipped (with the Microsoft C++ runtime DLLs of its release; OpenSSL, libjpeg-turbo and zlib are built into its DLL) | Apache-2.0 (OpenSSL: Apache-2.0; libjpeg-turbo: IJG and BSD-3-Clause; zlib: Zlib) |
| [Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2) | browser control, shipped | Microsoft license (see the package) |
| [.NET runtime](https://github.com/dotnet/runtime) | shipped (self-contained) | MIT |
| [MuPDF](https://mupdf.com) `mutool` | test oracle only, never shipped | AGPL-3.0 |
| [xUnit](https://xunit.net), [Playwright for .NET](https://github.com/microsoft/playwright-dotnet) | tests only | Apache-2.0, MIT |

The package holds the license texts of the shipped components in `licenses` and `web/pdfjs`.

## License

Copyright 2026 Assylias and RAM AI. [Apache License 2.0](LICENSE).
