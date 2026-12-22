# VersoPDF architecture

What the code cannot tell a reader: the rules it follows, the facts about its dependencies that explain its choices, and the options that were rejected. Everything else (messages, options, menus, flows, limits) is in the code, which is the reference. Code comments cite the stable IDs defined here (`F1`…`F29`, `S1`…`S7`, `L10N`, `D1`), never section numbers.

## Purpose and scope

VersoPDF is a PDF reader for Windows 11 with tabs. The stock pdf.js viewer runs in WebView2 and does the reading and editing; qpdf rewrites files (flattening, removing deleted content, page organisation); a .NET WinForms host owns windows, files and every decision that touches the disk.

Priorities, in order: never damage the user's files; keep untrusted PDF content inside the WebView2 renderer and qpdf; keep pdf.js unmodified, so that a pdf.js security update is a version change plus a green test suite; start and open documents fast (nothing is added to startup or to opening a file unless it is deferred).

Out of scope: editing existing text beyond one paragraph in its place (F24), cryptographic signatures, macOS and Linux, recovery of unsaved annotations after a crash or a session restore, an installer, XFA forms, flattening PDFs with an open password, a choice of free-text font (pdf.js writes Helvetica with WinAnsi encoding).

## Process model

```
VersoPDF.exe (WinForms)                           WebView2 runtime (separate processes)
  InstanceGuard (mutex + pipe) <-- later launches   browser process (one per environment)
  MainForm, TabStrip, RibbonBar                     GPU and utility processes
  DocumentTab n -- WebView2 control n ----------->  renderer of tab n (its own origin)
    WebServer (WebResourceRequested)                  pdf.js viewer + bridge.js, pdf.js worker
    BridgeValidator (page -> host messages)
  SafeFileWriter, DocumentCleaner, FlattenService,
  PageWriter --> QpdfRunner --> qpdf.exe (child process in a Job Object)
```

- One `CoreWebView2Environment` at a time, one WebView2 control per tab. Each tab has a random origin `https://versopdf-<16 hex>.invalid`, never reused, with InPrivate controllers: nothing a page stores survives the tab. `.invalid` cannot resolve, so a request that escaped interception would never reach the Internet.
- A distinct origin is a distinct site, so with site isolation two tabs never share a renderer: a renderer crash takes down one tab only. A crash of the browser process closes every tab: the host waits for `BrowserProcessExited` (at most 10 s), creates a new environment and reloads each loaded tab from its last saved version, or from its unsaved inserted PDF (F21 working copy, which survives); tabs not loaded yet (lazy session restore) have no WebView2 and stay as they are. At most two recreations in 5 minutes (`CrashPolicy`); after that the tabs show an error. After a yes to Windows' shutdown query, the recreation waits for the shutdown to be cancelled (see "Saving"). Whatever the crash, only the changes held by the page (annotations, form values, unsaved page order) are lost: they are reported as lost and no longer make the tab modified; an unsaved insertion is not lost and keeps it modified.
- Every byte the page receives (pdf.js, the document, signature images) is served by the host through `WebResourceRequested`; `bridge.js` is injected with `AddScriptToExecuteOnDocumentCreatedAsync`.
- qpdf is started on demand as a child process of the host.

## Where untrusted data is parsed

| Data | Parsed by | Bounds |
|---|---|---|
| PDF content (open document, file to insert) | pdf.js in the sandboxed renderer; qpdf (flatten, clean, page operations, markup check of a file to insert) | host: 1 GiB per file read, `%PDF-` in the first KiB; bytes from the page at most 1 GiB; qpdf: Job Object, 30 s, 1 GiB, one process |
| qpdf output (JSON derived from the PDF) | host, `System.Text.Json` | 16 MiB per run, depth 64; text sanitised before display |
| Bridge messages (the page may be compromised) | host, `BridgeValidator` | 4 KiB, closed schema |
| Single-instance frames (another process of the same user) | host, `InstanceGuard` | 64 KiB, 100 files, absolute paths only |
| Requests of the page | host, `WebServer` (`System.Uri`, generated regular expressions) | exact scheme, host and port; allowlist of files, `/doc/<id>`, `/signature/<id>` |
| An HTML file to print (F31) | Chromium in a hidden WebView2 of its own, script off; the host answers every request (`HtmlPrinter`, `System.Uri`) | 20 MiB the page, 20 MiB a file, 300 files, 100 MiB in all, 30 s to load, 60 s to print; pictures, styles and fonts at the top of its own folder and in the `…_files` folders there only, none at a drive or share root, in Downloads or in a mail client's temporary folder |
| External links from the page or the PDF | host, `NavigationPolicy` (`System.Uri`) | 2048 characters, `http(s)` and `mailto` only |
| Signature images | pdf.js in the renderer; the host reads only the PNG/JPEG header for the size | 5 MiB |
| Files dropped on the page | WebView2 file objects, `DroppedFiles` | 100 files, drive-letter paths only, one drop at a time per tab |
| Files dropped on native surfaces (only the user can drop there) | WinForms | no count bound; UNC paths allowed |
| A page's content stream (F24) | `textedit.js` in the renderer (a scanner that gives up on anything unexpected); the host and qpdf only carry it | 48 MiB; the host never reads it |
| Edited paragraph (F24) | host, `TextEdit` | 64 MiB, closed schema, 500 lines, coordinates, font name and colour checked |
| Page order (F21) | host, `PageOrder` | binary little-endian int32, at most 100 000 entries, each a page of the source |
| Picture of a page (F27) | drawn by pdf.js in the renderer; read by the text recognition of Windows (`Windows.Media.Ocr`) in the host | raw grey pixels, at most 10 000 a side and 25 million; nothing is decoded in the host |
| Picture of a page to redact (F28) | drawn by pdf.js in the renderer; compressed or copied by the host | raw pixels of exactly the announced size, or a JPEG of which the host reads the header only; at most 10 000 a side and 12 million pixels |
| Contents of pages that share resources with a redacted one (F28) | decompressed by qpdf; the host looks for names in them (`/` to the next delimiter) | files of the private folder, read one at a time; a name found too many keeps a resource, one that cannot be looked for stops the copy |
| `settings.json` | host | 1 MiB, every value validated as when produced |

The host never parses PDF syntax. Two byte searches are not parsing: the `%PDF-` / `%%EOF` shape check and the `/ByteRange` / `/Encrypt` search that keeps signed and encrypted files incremental. The .NET code exposed to untrusted data is limited to JSON, URI, text decoding, regular expressions, path normalisation, the PNG/JPEG size header, the binary page order, the pixels of a page (copied and turned) and drag-and-drop: no network, TLS, XML or image decoding in .NET. This is what makes a self-contained .NET runtime acceptable.

## Requirement IDs

Tests carry `[Trait("Req", "<ID>")]` with these IDs; code comments cite them.

| ID | Current behaviour |
|---|---|
| F1 | A PDF opened from Explorer opens in a new tab of the running instance, never in a second window. |
| F2 | Tabs: open, close, switch with the usual shortcuts; the same file opened again activates its tab; closing the last tab leaves an empty window. |
| F3 | Reading: everything the pdf.js viewer does (zoom, search, outline, thumbnails, links, printing, text selection). |
| F4 | Annotation with the pdf.js editor: free text, image, drawing, highlight; a comment on a highlight, a drawing or an image. The comments of a document, those of other programs included, are shown with their author, date and replies. |
| F5 | Save and Save As without risk to the original; external changes are never overwritten silently; confirmation when a tab or the window closes with unsaved changes. |
| F6 | Flatten and Save As: annotations merged into the page content by qpdf; the original is never modified; open-password PDFs refused; annotations that cannot be flattened are listed before anything is written. Comments are not part of a page: the copy has none, not even hidden, and this is said first. |
| F7 | Sign: a ribbon button inserts a signature image from `%APPDATA%\VersoPDF\signatures\` in one click, 5 cm wide (at most 3 cm high), centred. |
| F8 | PDF forms (AcroForm): fill in and save; form JavaScript does not run. |
| F9 | Window position and size kept per PC and always brought back onto a visible screen. |
| F10 | "Register as PDF reader" writes file associations under HKCU without administrator rights; the default reader stays a choice in Windows Settings. |
| F11 | Interface preferences per PC (view modes, sidebar, default zoom, annotation tool defaults); a document reopens at the last page read. |
| F12 | A PDF dropped anywhere in the window opens in a tab; pdf.js never replaces the tab's document with a dropped file. |
| F13 | File dialogs start in the document's folder; the signature image picker keeps its own folder memory. |
| F14 | Deleted content does not stay hidden in a saved file: every save, modified or not, is rewritten by qpdf without old revisions, except signed or encrypted PDFs, saved incrementally. If qpdf fails, pdf.js's bytes are written and a banner says so; after a qpdf limit (time, memory, crash, output over 1 GiB) the tab stops cleaning. |
| F15 | File menu with recent files (10, per PC). |
| F16 | Original application and `.pdf` icon, drawn by a script in the repository. |
| F17 | In page scroll mode, each wheel notch at a page edge turns the page; Ctrl+wheel still zooms. |
| F18 | Dark "Graphite" theme for the whole interface, pdf.js included; pages stay white; Windows high contrast disables it. |
| F19 | Manage signatures: rename, delete to the Recycle Bin, choose the default; no preview drawn by the host. |
| F20 | Session restored lazily at startup; Ctrl+Shift+T reopens the last closed tab. |
| F21 | Organise pages from the pdf.js thumbnails (move, delete, copy, cut, paste, rotate, export a selection, insert a PDF), written by qpdf from the base: the saved version, or the unsaved result of an insertion or a rotation. A document with markup annotations allows selection, rotation and export only; a signed document needs the user's explicit consent; an open-password document has no page tools. |
| F22 | About box: version, honest build commit, folder of the running exe, pdf.js, .NET and WebView2 versions. |
| F23 | In page scroll mode, a scrollbar spans the whole document and shows the target page while dragging. |
| F24 | Edit text: the paragraph clicked is changed in its place, in its font, one at a time; nothing else on the page may change, or the edit is refused; unsaved until Save, undone as a whole. Scans, rotated text and text drawn by a form are refused; a signed document needs the consent of F21. |
| F25 | Combine files: several PDFs, as they are on disk and in the order chosen, into a new file that opens in a tab; none of them is changed. The bookmarks and properties are those of the first one. A file that needs a password is refused; signed files and unsaved changes are said first. |
| F26 | Password protection: a copy of the document as shown, with a password (AES-256), another one, or none; the open document keeps its own. The copy is written only once it opens with its password. Changing or removing a password needs the one that allows it; a document with restrictions only is refused. |
| F27 | Text recognition: the pages without text are read by Windows, on the PC, and their text is added unseen where it is printed, so that a scan can be searched, selected and copied. The look of the page does not change and pages with text are left alone. The result is unsaved until the user saves, and undone as a whole. Only the languages installed in Windows are used; another one is said. |
| F28 | Redaction: the user marks areas, then saves a copy, under another name, in which each marked page is a picture of what the screen shows of it, with those areas black, and nothing else. What could repeat the page elsewhere is left out of the copy: bookmarks, properties (except Microsoft's sensitivity labels), attachments, scripts, structure, named destinations, page labels, form data, programs' private data. The other pages keep their text, links, comments, fields and layers, unless they share their content with a marked page: they then become pictures too. The user can ask for every page: a new document of pictures. The copy is read again by qpdf and by pdf.js before it is offered, and the pages (and the file name) that still say the words blacked out are named. The document itself never changes; saving, flattening, exporting or closing it with marks says that they black out nothing, and printing it is refused meanwhile. |
| F29 | Ribbon: every command of the window and of the page in one place, in tabs by task (Home, Comment, Edit, Pages, Protect, View; Redact while areas are marked), with a File menu, the options of the tool in use, a search of tools, and a bottom bar for the page, the view and the zoom. Full, on one line when the window is small, or tabs only. It is the only bar. |
| F30 | The F5 key reads the file of the tab again when another program changed it since the tab read or wrote it (by content, as the external-change check of a save); unsaved changes are asked about first; unchanged, nothing happens. Only on the key: no watcher. |
| F31 | An HTML file opened (dialog, drop, Explorer) is shown at once as the PDF it makes, unsaved: a preview, printed in VersoPDF's temporary folder. Save asks where (the page's folder and name by default). No script, no network; only the files at the top of its own folder and in the `…_files` folders there (a page saved whole, renamed or not), none at a drive or share root, in Downloads or in a mail client's temporary folder, where unrelated files gather. The HTML itself is never a tab; a preview is never a recent file or part of the session. |
| F32 | Create a signature: drawn with the mouse, a pen or a finger, or a typed name in a handwriting font installed with Windows or Office; black or blue ink; saved as a PNG with a transparent background in the signatures folder, then used as any other (F7, F19). |
| L10N | Every host string is externalised (CA1303 is an error in `src/`); pdf.js follows the application language. |
| D1 | `update.ps1` installs or updates a release zip without ever damaging an installation or a user folder (rules in "Build, dependencies and packaging"). |
| D2 | `build.ps1 package` makes no release zip while the shipped pdf.js, qpdf or .NET runtime has a known vulnerability, or when that cannot be checked unless explicitly allowed; the published pdf.js and qpdf, and the qpdf the tests use, are those `deps.json` pins (rules in "Build, dependencies and packaging"). |

`S6` has a second use: the pdf.js canary tests carry it too, because they guard the integration rules that keep a pdf.js update safe.

## Security rules

Invariants that span the code. Each one is tested; the tests carry its trait.

- **S1 — no path from the page.** Bridge messages carry no path and no document number (the host knows which tab spoke); the page never chooses a file to write. The only file objects accepted are those WebView2 attaches to `filesDropped` (`BridgeValidator`, `DroppedFiles`, `DocumentTab`): a dropped file becomes a tab, written only by a later user command. `/doc/` is served only to its own tab and signatures by opaque id (`WebServer`); every save, export and attachment target comes from a host dialog; `bridge.js` refuses pdf.js's own open paths.
- **S2 — locked navigation, no network.** Only the tab's viewer URL loads; sub-frame navigations are cancelled. A link leaves the page only when it is user-initiated and asks for a new window, after a confirmation that shows the real URL: `http(s)` opens in the default browser, `mailto` in the mail client with only the recipient, `subject`, `body`, `cc` and `bcc` kept (`NavigationPolicy`, `ExternalLinkHandler`). The URL shown and launched is rebuilt with the host in punycode (`Uri.IdnHost`), for `mailto` too: `Uri.AbsoluteUri` keeps a Unicode host. The page has no network: every request is answered by the host from an allowlist (`WebServer`), under a CSP that allows no `eval` (only `'wasm-unsafe-eval'`, for pdf.js's WebAssembly decoders), and browser arguments make any other network attempt fail (`WebViewFactory`).
- **S3 — no PDF scripting.** `enableScripting` and `enableXfa` are off (`bridge.js`), and the scripting engine is not shipped at all (`build.ps1` filter): a future option rename would end in a 404, not in script execution.
- **S4 — production browser settings, isolated test mode.** No DevTools, context menu or browser accelerators; `WEBVIEW2_*` variables cleared (`WebViewFactory`). Everything that opens a debugging port or scripts dialogs lives in `VersoPDF.TestMode.dll`, never in the package (`build.ps1` publish and package checks); `TestModeLoader` loads it only with `--test-mode` on the process's own command line and the DLL next to the exe. Arguments from the single-instance pipe are never options (`InstanceGuard`, `CommandLine`).
- **S5 — bounded qpdf.** `QpdfRunner`: argument list without shell, qpdf only from `<exe folder>\qpdf\` (in test mode only, `--qpdf-dir` may name another folder), Job Object (1 GiB, one process, kill on close, no error dialog), 30 s per run, output bounded to 64 KiB (16 MiB for the flatten JSON), private temporary copies as inputs. A password (F26) goes to qpdf through its standard input only (`@-`), never in an argument, a file or the log. qpdf is created inside its job (`CreateProcessW` with `PROC_THREAD_ATTRIBUTE_JOB_LIST`), so it never runs outside it; if the job cannot be applied, qpdf is not created. It inherits only its standard handles (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`). The limit covers its output too: once qpdf has exited, its pipes must close within the rest of the run's limit (at least 1 s), otherwise the run is a timeout and its output is discarded (a process that inherited a write end would keep them open). The cleaner has one deadline for both its runs: 15 s plus 1 s per 20 MiB, at most 30 s (`DocumentCleaner`). The original is never an input.
- **S4 — production browser settings, isolated test mode.** No DevTools, context menu or browser accelerators (F5 and Ctrl+R never reload the page; the F5 key is the window's, F30); `WEBVIEW2_*` variables cleared (`WebViewFactory`). Everything that opens a debugging port or scripts dialogs lives in `VersoPDF.TestMode.dll`, never in the package (`build.ps1` publish and package checks); `TestModeLoader` loads it only with `--test-mode` on the process's own command line and the DLL next to the exe. Arguments from the single-instance pipe are never options (`InstanceGuard`, `CommandLine`).
- **S5 — bounded qpdf.** `QpdfRunner`: argument list without shell, qpdf only from `<exe folder>\qpdf\` (in test mode only, `--qpdf-dir` may name another folder), Job Object (1 GiB, one process, kill on close, no error dialog), 30 s per run, output bounded to 64 KiB (16 MiB for the flatten JSON), private temporary copies as inputs. qpdf is created inside its job (`CreateProcessW` with `PROC_THREAD_ATTRIBUTE_JOB_LIST`), so it never runs outside it; if the job cannot be applied, qpdf is not created. It inherits only its standard handles (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`). The limit covers its output too: once qpdf has exited, its pipes must close within the rest of the run's limit (at least 1 s), otherwise the run is a timeout and its output is discarded (a process that inherited a write end would keep them open). The cleaner has one deadline for both its runs: 15 s plus 1 s per 20 MiB, at most 30 s (`DocumentCleaner`). The original is never an input.
- **S6 — safe writing.** `SafeFileWriter`: bytes without the `%PDF-` / `%%EOF` shape are refused; temporary file in the target folder, flushed to disk, the external-change check made again, then `ReplaceFile` with a backup name (5 attempts on sharing violations); a file deleted meanwhile is an external change, never recreated. The original is never destroyed: a failure leaves it in place or, at worst, under the backup name, which the user is shown. The backup's deletion after the replace is retried briefly; a backup that stays is named in the log. Locked or read-only files give a clear message and Save As. Disk writes in progress are awaited (up to 30 s) before the process exits (`Program`); only the writes themselves, on the thread pool, are tracked, never an operation that needs the UI thread to finish (flatten, export, insert), which could not complete once the window is gone.
- **S7 — pinned pdf.js.** `deps.json` pins the release zip by SHA-256; `build.ps1 restore` writes a per-file manifest that is also the web server's allowlist; the page reports its pdf.js version and a mismatch fails the tab (`BridgeValidator.PdfjsVersion`).

Rules without an ID of their own (where tested, the tests carry the ID of the requirement they protect):

- **Opened paths.** Every path opened as a document (command line, single-instance pipe, dialogs, drops, session, recent files, file to insert) goes through `DocumentRegistry.NormalizePath`: no device namespace, device name, alternate data stream or `PIPE` / `MAILSLOT` / `IPC$` share; then at most 1 GiB and `%PDF-` in the first KiB.
- **Write targets.** A file open in another tab is never the target of a save, export or flatten, and a flatten never targets its own tab's file; files are compared by identity (volume and file ID), whatever the spelling (`FileIdentity`, opened for its metadata only, so a file held without sharing still has one). A program that saves with `ReplaceFile` gives the file a new ID, so a write target is also compared with the current identity of each tab's path, read at write time only, in parallel and within 2 s overall: a share that does not answer cannot hold a save, and an identity read too late is unknown (the identity read at open and the path still apply).
- **Mail attachments.** A PDF opened from a mail is a copy in the mail client's temporary folder, deleted with it: Save asks for a place, starting in Documents, as Save As does (`MailAttachments`, decided on the path alone).
- **Attachments.** An attachment is saved only from a `blob:` URL of the tab's origin, to a file chosen in a host dialog, with an extension allowlist; a download named like the document is cancelled (`DocumentTab`, `MainForm.Tools`).
- **Displayed text.** Untrusted text shown in native UI (annotation contents, file names, signature labels) goes through `DisplayText.Sanitize`: control, format and bidi characters removed, combining marks and length bounded.
- **Opening errors.** A title line, an empty line, then what happened and what to do; the file by its name, with its folder where it helps, both as displayed text (`OpenErrorMessage`, F2, F20).
- **Process hardening.** DLL search is limited to System32 and the application folder at startup. WebView2 events are locked: permissions denied, external schemes and basic authentication cancelled, script dialogs suppressed (`DocumentTab`).
- **Single-instance trust.** The pipe admits the current user only; a client forwards files only to a server that is the same exe at an integrity level not below its own, and an elevated primary refuses non-elevated clients (`InstanceGuard`).
- **Logs.** No document content; documents are named by file name, and the user profile folder is written `~`; text from other processes or qpdf is bounded to one line without control characters (`Log`).

## Accepted limitations

Design facts, chosen knowingly:

- qpdf parses untrusted PDFs with the user's rights, on private copies, inside a Job Object (memory, one process, kill on close); with F14 it runs on every save of an unsigned, unencrypted document. A stronger sandbox was a decision, not an oversight: an AppContainer or a low-integrity token was tried and worked, and was not retained because it needs either an undocumented API (`NtCreateLowBoxToken`) or per-user registry and profile writes (`CreateAppContainerProfile`).
- Parser differential: pdf.js and qpdf may read a crafted PDF differently, so a rewritten file could display differently. Guards: exit code, file shape, page count (see "Saving" for each role).
- A crash of the WebView2 browser process closes every tab; unsaved annotations live in the renderer and are lost with it.
- WebRTC from the page is limited by browser arguments only; using it requires code execution in the page, which PDF content does not have (S3), and every permission request is denied.
- A compromised renderer can attach to `filesDropped` only files the browser gave it (dropped by the user, or picked in pdf.js's image picker); the host opens them in tabs and writes them only on a user command.
- In a redacted copy (F28), a page left alone keeps what is hidden in it, the part of a picture it crops included, even when that picture is also on a redacted page; every page as a picture is the answer. A font used by both keeps the shapes of the letters of both, never their order. What is blacked out in a scan has no words to look for elsewhere.
- The page that draws the pictures and checks the copy is the one that holds the untrusted document (F28): code running in it could give a picture that is not black. PDF content has no code there (S3).
- A redacted page cannot be searched any more, nor read by a screen reader, and the structure tree of the whole document goes: it repeats the text of the pages (`/ActualText`, `/Alt`).
- The external-change check compares size and date first; a change that keeps both is not detected (hashing every file at every save would cost a full read).
- An undone change (Ctrl+Z) may leave a tab marked modified.
- In a tagged PDF, the structure element of a deleted page stays in the structure tree.
- In test mode, any local process can connect to the CDP port while a test runs. Test mode needs `VersoPDF.TestMode.dll` next to the exe and `--test-mode`; neither the package nor `update.ps1` accepts that DLL, and placing it there already requires the user's rights.
- The text recognition of Windows (F27) is native code of Windows run in the host on pixels an untrusted PDF chose. It gets no file format and no size the host has not checked, and runs only when the user asks; a separate process would need its own sandbox for a surface that small.
- A page with any text of its own is not read (F27), its pictures included: the alternative is text found twice.
- The executable is not code-signed.
- An HTML page becomes a PDF without its script and without anything from the network (F31): pages drawn by script and remote pictures come out incomplete.

## Bridge contract

- Page to host: `chrome.webview.postMessage`; host to page: `PostWebMessageAsJson`. Bytes never travel as JSON: page to host (saved bytes, page orders, pictures of pages) they go through WebView2 shared buffers that the host allocates at the announced size; host to page, document bytes are served at `/doc/`.
- The schema is closed. `BridgeValidator` checks the source URL, the size before parsing, the depth, duplicate properties, the version, the type, exactly the listed fields, integer literals and ordinal enumerations, then the state rules (`ready` first, answers only to the request in progress). It never throws; rejected messages are counted and logged with a rate limit. The page trusts its host less formally: it checks `v`, `type` and the type of each field it uses, and ignores anything else.
- Most commands start in the native UI; otherwise the page answers host requests or reports state. Nine page messages start something, each bounded by the validator and the tab's state: `insertRequest`, `exportRequest`, `combineRequest` and `passwordRequest` open a host dialog, `rotateRequest` turns the selected pages in an unsaved copy, `pagesGuard` asks the signed-document question, `redactRequest` starts the marking of what to black out (F28), `ocrRequest` starts the text recognition (F27), `filesDropped` opens the dropped files in tabs without a dialog (one drop at a time per tab). A compromised page can at worst open files the user dropped, or cause banners and dialogs the user cancels.
- Versioning: every message carries `v`; host and `bridge.js` ship together, so there is no negotiation. A schema change updates `bridge.js`, `BridgeValidator` and its tests together; a breaking change bumps `v` on both sides.
- No message carries a path (S1). `bridge.js` displays no text: the host shows everything in its language (the only exception is the page number bubble of F23: digits and the document's page labels).

### The ribbon (F29)

- The ribbon is native, so that it is there before any page, with no document open, and while a page loads or hangs. It holds no rule of its own: a command is one the window already has, or a press of the button that pdf.js or `bridge.js` has for it in the page (`ribbon.js`), whose guards then apply and whose refusals are explained as before. The host only dims what would be refused.
- pdf.js's bar is hidden by a style sheet, not removed: its buttons are what the ribbon presses, and the pages panel and the find bar live in it.
- The page reports what the ribbon shows with one message, `viewState` (a closed schema like the others), at most every 40 ms. It decides nothing: a page that lies only draws its own ribbon wrong.
- The bar of before is gone, in the delivered application and in test mode. Tests give the ribbon's commands (test command `ribbon`), which press pdf.js's own buttons, so the page's guards still decide; `menu` and `toolsMenu` are the ribbon's File menu. pdf.js's "»" menu stays in the page, hidden, with the items the features add to it for a version without the ribbon (E-PJ-20, 21, 23 check them there).

## pdf.js integration

Rules:

- The official release zip (non-legacy build), pinned by SHA-256 (S7). No pdf.js file is modified, `viewer.html` included.
- Official configuration first: `AppOptions` through `PDFViewerApplicationOptions` in the `webviewerloaded` listener, URL parameters, the public document API.
- Every customisation lives in `src/VersoPdf/bridge/bridge.js`, plus the theme sheet, generated by the host (`ThemeCss`) and adopted by `bridge.js`. An internal of pdf.js (members of `PDFViewerApplication`, event bus events, DOM ids, CSS variables) is used only when unavoidable; each one is listed with its reason and its test in the numbered list at the top of `bridge.js`.
- Canary rule: each internal is covered by a test that fails if pdf.js changes it: a canary (`E-PJ-*` in the running application, `U-PJ-*` on the restored pdf.js files) or a functional test named in the list. A failing test after an upgrade means `bridge.js` must be adapted; the test is never weakened.

Upgrade procedure: change version, URL and SHA-256 in `deps.json` and `BridgeValidator.PdfjsVersion`; `build.ps1 restore`; run the whole suite, end-to-end included; for each failing canary read the pdf.js change and adapt `bridge.js` and its list. Then re-check the option values, the shipped-file filter (new files, a moved scripting engine), the CSP (pdf.js must still need no `eval`), and the dependency facts below that name pdf.js.

## Saving, flattening and qpdf

A save asks the page for its bytes (`saveDocument`, or the original bytes when nothing changed), cleans them, and writes them with `SafeFileWriter` (S6) after an external-change check: if the file on disk differs from the version the tab last read or wrote, the user chooses Overwrite, Save As or Cancel. The written bytes become the tab's reference version, used for reloads after a crash or a page operation. The operations of a tab (saves, flatten, export, insertion, text recognition) run one at a time; closing the tab waits for all of them, those queued behind the running one included, before its confirmation (a text recognition, which may last minutes, is not waited for: the user is asked whether to stop it, F27), and an operation requested while the close checks or asks is carried out before the tab is checked and asked about again (F5). The window's close confirmation does the same across its tabs: an operation requested on any tab while it waits (on a tab idle until then too), checks, asks or saves (one answered "Don't save" included) is carried out, then the tabs are checked and asked about again; a tab with such a request is asked about once it is done, and the confirmation's own saves are not new requests. An operation whose tab was closed, or whose window is closing, stops after its current step without touching the tab or showing anything, except a write that left the original under its backup name, which is still reported. The window is closing only once its close is final: Windows' shutdown query (`WM_QUERYENDSESSION`) raises the closing event, but the window closes only at `WM_ENDSESSION(TRUE)`, and a cancelled shutdown leaves it open and working. Between its yes to the query (session and settings written then) and `WM_ENDSESSION`, the window still saves, but writes no other session, shows no error box and holds back an engine recovery: the WebView2 browser process may end first, with Windows, and the tabs it fails must still reopen at the next startup (F20). A cancelled shutdown runs the recovery held back and catches the session up; so does a query never followed by `WM_ENDSESSION` (a probe, from an installer or Restart Manager), two minutes after it (`ShutdownAgreement.Limit`). A new query, or a close for another reason, while the window still agrees writes the current session, then agrees again or closes; a query refused meanwhile (something pending) writes it too, without changing the agreement, since "Shut down anyway" may follow. Every session write keeps the tabs failed only because the engine stopped (their files are fine, whether the recovery runs, is held back or was given up) and leaves out those failed for their own reason (`Session.Reopens`). `SafeFileWriter` refuses any bytes without the `%PDF-` / `%%EOF` shape, whatever produced them.

qpdf has eight roles, all through `QpdfRunner` (S5) on private copies, each with its own acceptance rule:

- Cleaner (`DocumentCleaner`, F14): rewrites every save without old revisions; signed or encrypted files stay incremental. Accepted on exit code 0 only, an output of at most 1 GiB (a larger one is never read), the file shape and the page count the tab reported; otherwise pdf.js's bytes are written with a banner, never a failed save, and after a qpdf limit (time, memory, crash, output over 1 GiB) the tab stops cleaning.
- Pages (`PageWriter`, F21): writes reorders, extracts, rotations and insertions from the base, pdf.js supplying only the wanted order. An insertion whose result would exceed the page limit of the bridge (100 000) is refused before `--pages`. Accepted on exit code 0 or 3, the file shape and the expected page count; with 3 (qpdf repaired a damaged file) the original is never overwritten, a Save As is offered instead.
- Flatten (`FlattenService`, F6): writes a new file. A password check without an answer from qpdf (missing, time or memory limit, crash, unknown exit code) fails at once, without a question. Accepted on exit code 0 or 3, at most 1 GiB, a post-check of the annotations that remain (shown before writing) and `qpdf --check`; there is no page count.
- Combine (`PageWriter.Combine`, F25): writes a new file from whole files, with the acceptance of the pages role.
- Password (`PasswordWriter`, F26): writes a new file. Accepted on exit code 0 or 3, the file shape, the state asked for (an open password, or no encryption) and the page count read with the new password.
- Recognised text (`OcrWriter`, F27): adds a content stream and fonts to the pages read, with `--update-from-json`. The stream comes before the page's own content, which is neither decoded nor changed: both start from a clean graphics state, so neither can move the other. Accepted on exit code 0 or 3, the file shape and the page count; a page whose box does not have the shape of its picture is left out.
- Redaction (`RedactionWriter`, F28): a copy rewritten with `--pages` (each page then has its own object and all it inherits), read as JSON, and changed with `--update-from-json`. Nothing is removed from a marked page: a new page takes its object, with its picture. The catalogue, the trailer, the properties, the other pages, their annotations, forms and pictures keep only the keys of a list; every annotation of a marked page becomes null, so that nothing can lead to it; a list of resources shared by several pages is cut down, for each page left alone, to the names its content uses. Accepted on exit code 0 or 3, the file shape, the page count, and the result read again: a redacted page is three objects with known keys. Any shape not understood writes nothing. With every page as a picture, the source is not read at all, but for its sensitivity labels and its restrictions (`--copy-encryption`): a new document is written with `--json-input`.
- Markup check (`MarkupScan`): lists the markup annotations of a file to insert.

## Editing text (F24)

pdf.js and qpdf cannot edit text, and an engine that can would be a second PDF parser to ship. An edit therefore changes as little as possible, and the result is checked by drawing it:

1. The page (`textedit.js`, injected by the host at the first use, so startup is unchanged) finds the paragraph with pdf.js's text content and the drawn page: table rules and column starts part neighbours. The host sends the page's decoded content stream and its font names (`TextEditWriter.ReadAsync`).
2. The page scans the stream, finds the commands that draw the paragraph, and removes those alone: every other byte stays. What it does not understand, it refuses.
3. The host prints the new text as a PDF of its own (`TextPrinter`: a WebView2 without script or network; Chromium shapes it and embeds a subset of the installed font), imports it with `qpdf --overlay`, and gives the page its own content and resources back with `--update-from-json`, followed by the new text. The overlay's result is never kept: it wraps the page in a form, and MuPDF draws Word's filled and outlined bold heavier there.
4. Guard: the page is drawn again by pdf.js, without annotations, and compared with the page before the edit (when they differ, with a fresh copy of that document: what two copies look like can depend on the page each drew first). One pixel different outside the old and new lines, or a line missing from the text, and the edit is refused. Only then does it become the tab's working copy, like an insertion (F21).

The new text sits in marked content (`/VersoText`) that gives its font, size, colour and lines, so that it can be edited again. Nothing moves to make room: text goes on only over empty background, meaning no edge (one colour or a smooth gradient, such as a slide's box) close to the paragraph's own background. One style per paragraph.

## Dependency facts

Measured behaviours that justify choices in the code: the fact, then the consequence.

### pdf.js 6.5.438

- `enableScripting` defaults to `true`. → It is set to `false` and the scripting engine is not shipped (S3).
- The non-legacy build uses very recent JavaScript (`Math.sumPrecise`, iterator helpers, `URL.parse`). → The host requires WebView2 157 or later (`WebViewFactory.MinWebView2Version`).
- `saveDocument` returns the original bytes plus an incremental update, and resets pdf.js's modified flag in a `finally`, even when it fails. → The host owns the dirty flag and clears it only after a successful write.
- pdf.js reports only the first change after a save (`onSetModified`), and its own annotation hash changes with the zoom. → `bridge.js` compares a view-independent hash of `annotationStorage.serializable` with the last saved one.
- pdf.js's Save falls back to downloading the original when `saveDocument` fails, silently dropping annotations. → It is never used; the host asks for the bytes.
- Free text is written in Helvetica with WinAnsi encoding, and without an appearance stream when a character does not fit. → The flatten pre-check lists such annotations with their characters (F6).
- A comment is the text of an annotation (`/Contents` and a `/Popup`): pdf.js has no note on its own, none on a free text, and writes no author. With `enableComment`, it also shows saved comments differently: no author, a reply in place of the comment it answers, sticky notes not at all, and a list without them. → The annotation layer is kept without its comment manager and the list is hidden (internal no. 29). Its popup is placed beside the annotation, so with a drawing (whose padding follows the zoom) its rectangle changes with the zoom. → `bridge.js` leaves that rectangle out of the hash.
- An inserted image starts at one point per pixel, capped at 75 % of the page, and no option sets its size. → `bridge.js` resizes the new stamp editor to the size computed by the host: 5 cm wide, at most 3 cm high (internal no. 6).
- A `CREATE` request sent before the page's editor layer exists is lost without error. → Signature insertion waits for the layer.
- pdf.js's signature tool vectorises an image to monochrome outlines and stores it in `localStorage`. → `enableSignatureEditor` is off; F7 inserts the real image with the image tool.
- `TextRenderer` (GDI) blends glyph edges with black and writes them opaque on a transparent bitmap. → A typed signature is drawn by GDI+ (`DrawString`, antialiased in grey levels); a filled `GraphicsPath` of the name shows seams where a script font's strokes meet, so the path gives only the extent (F32).
- Windows gives touch and pen input to a window as mouse messages when it does not handle pointer messages. → The signature pad reads the mouse only; strokes are recorded as points and drawn again at 3 times the pad, never captured from the screen (F32).
- `isOffscreenCanvasSupported` is required to save image annotations. → It stays `true`.
- A resize of the page sets a fitted zoom again, even unchanged, and a zoom event closes the free text being typed. → While one is open, `bridge.js` holds the resize back (banner, window) until it is closed, and a mouse click on a banner button leaves the focus in the page (F4).
- `focusout` on a free-text editor is ignored after the window loses focus. → Text being typed is committed with the editor's Ctrl+Enter before a save, a comment being typed with the Save button of its box.
- A PDF dropped on the viewer replaces the tab's document; Ctrl+O opens pdf.js's own file input even when its button is hidden. → `bridge.js` takes drops in the capture phase and refuses non-image file pickers; the host intercepts Ctrl+O.
- The pdf.js page rebuild (`extractPages`) loses form values, shows hidden optional-content layers, drops XMP, `/Lang`, `/MarkInfo`, `/PageMode`, `/PageLayout` and `/ViewerPreferences`, breaks `/PageLabels`, changes `/ID` and moves a signature dictionary into an object stream. → Page writes use `qpdf --pages` (F21).
- During a page reorder, pdf.js loses or moves unsaved annotations (an editor of a deleted page is written on the page that takes its place; closing the Undo bar deletes an editor of another page). → No reorganisation of an annotated document, and annotation tools are off while page changes are unsaved.
- Saving annotations, then reordering, puts new annotations on the wrong pages (editors are numbered in displayed order). → Page operations start from the saved version with no editor in progress.
- pdf.js's "Rotate clockwise" turns the view of every page, never the document. → Saved rotation is a separate item of the pages panel (F21).
- The pages panel's "+" replaces the document in the page, and "Export selected…" downloads the extract under the document's name. → Both are intercepted and done by the host; a download named like the document is cancelled.
- Undoing the only deletion leaves an identity page mapping, and `pagesCount` stays the original count after a paste. → An identity mapping counts as unchanged; the count comes from `pagesMapper.pagesNumber`.
- With no page checked, Delete in the thumbnails deletes the annotation selected on the document. → `bridge.js` stops Delete and Backspace inside the pages panel.
- After a change of pages, pdf.js shows a page of its own choice in a timer, and it records the place a resize zooms back to only after a scroll, a frame late. → Ctrl+Home and Ctrl+End jump in a timer of their own, after pdf.js's, and record the new place at once with `update()` (F3).
- View events fire while a document applies its own `/PageMode` and `/PageLayout`. → View changes become preferences only after `documentinit` and shortly after a user action (F11).
- pdf.js keeps its own last-page memory per origin, and tab origins are never reused. → `viewOnLoad = 1`; the host stores the last page per document fingerprint.
- `viewerCssTheme = 2` gives only Firefox's dark palette; pdf.js has no colour options. → A host-generated sheet redefines pdf.js CSS variables, inside `@media (forced-colors: none)` so that an adopted sheet never overrides pdf.js's high-contrast rules (F18).
- In page scroll mode the container holds only the shown page, so the native scrollbar spans one page and disappears when the page fits. → `bridge.js` draws a document scrollbar (F23). `#viewer` is not the container's first child, so it is read by id.
- pdf.js leaves a few pixels of margin above and below a page. → `bridge.js` detects a page edge with a 16 px tolerance (`EdgeSlackPx`, F17).
- `viewer.html` carries its own meta CSP, and pdf.js uses neither `eval` nor `new Function`. → Both policies apply; the host's header can forbid `eval` and inline styles.
- For text that leans, pdf.js compares positions after dividing both coordinates by the horizontal scale: words stretched differently (`Tz`) each become a line. It takes composite fonts that differ by `/DW` alone for one font, and a font whose widths are all equal for a monospaced one. It drops the space after a word that ends less than 0.03 em before the next. → `InvisibleFont` fits words with fonts of several widths, `OcrWriter` gives each a `/W`, and no word reaches the next (F27).

- `render()` waits for animation frames, which a hidden tab does not get, except with the intent `print`; it draws the layers and the annotations of the printer, not those of the screen: an annotation without the Print flag, as some programs leave them, is missing, and one for the printer alone appears. → F28 draws with it, after giving each layer the state it has on the screen (`setVisibility`) and each annotation a `noPrint` in the document's `annotationStorage`.
- After a save, the page still shows the document it opened, with what was added since kept apart (`annotationStorage`): `render()` does not draw it. → `redact.js` draws from the saved bytes, opened apart, which are also what the copy is made from.
- An element with an `id` is also a property of `window`. → `redact.js` marks itself loaded with a name that no element has.
- A toolbar button pressed by script has `detail` 0, which pdf.js takes for the keyboard: it then puts an empty text, or asks for an image, in the middle of the page. → `ribbon.js` sends a mouse click (`detail` 1).
- Turning on the highlight tool keeps the text selected but does nothing with it. → `ribbon.js` then asks for its highlight or its comment ("editingaction").
- Just after a change of pages, pdf.js gives the focus to a thumbnail, which closes an open menu, and a thumbnail takes the size of its page only when its picture is drawn. → A test waits for both before it clicks in the panel.

### qpdf 12.4.4

- `--update-from-json` reads a stream's base64 from the file as it is, without JSON escapes. → `TextEditWriter` writes it unescaped (.NET escapes `+` by default).
- `--overlay` turns the page into two forms, `/Fx0` (the page) and `/Fx1` (the overlay), with the page's resources in the first. → F24 takes the resources from there.
- `--requires-password` exits 0 when an open password is needed, 3 when the file is encrypted with restrictions only, 2 when it is not encrypted. → Flatten and insert refuse exit 0; restrictions-only files are processed and keep their encryption.
- `--flatten-annotations=all` silently leaves annotations without an `/AP /N` appearance and still exits 0. → `FlattenVerifier` lists them before flattening and checks what remains after.
- `--flatten-annotations` takes an annotation off its page but leaves it in the file, with the text and author of its comment, while its popup (`/Parent`) or the structure of a tagged document (`/OBJR`) refers to it. → `HiddenComments` takes the popup off and empties every comment annotation that is on no page, with `--update-from-json`; the copy is read again, and refused if one is left (F6).
- Fields with `NeedAppearances` true are flattened only with `--generate-appearances`, which may replace unsupported characters with `?`. → The user is warned before flattening such a form.
- `--decode-level=none --compress-streams=n` rewrites the whole file without orphan objects and copies streams unchanged; exit 3 means qpdf repaired a damaged file. → The cleaner uses these options and accepts exit 0 only.
- qpdf keeps `/ID[0]` and creates one when missing. → A file without `/ID` gets a new pdf.js fingerprint once (its last page read is forgotten once); page writes keep the F11 key.
- `--pages` keeps the catalogue, form values, layers, metadata, page labels and owner-password encryption, retargets links and outline entries, leaves an entry to a deleted page without destination, and does not take the outline of an inserted file. `--empty` drops the catalogue (hidden layers would show). → `PageWriter` always starts from the base document, never `--empty`.
- `--rotate` counts pages after `--pages`, adds to the rotation a page has, and turns one copy of a page without the other. → A rotation carries the order shown and the positions to turn; the page sends those as negative numbers (F21).
- A password longer than 127 bytes is encrypted without an error, and the file does not open with it. → The length is limited before, and the copy is opened with its password before it is written (F26).
- `--show-encryption` exits 0 with a wrong password too; its text names the password given (owner, user or incorrect). → F26 reads that text.
- qpdf reads `--password` and `--encrypt` arguments from `@-` (standard input), one per line, as UTF-8. → No password in a command line, which other processes can read.
- qpdf accepts an `@file` argument list. → The page list goes through `pages.args` and never meets a command-line length limit.
- `--update-from-json` reads a stream's base64 as it is in the file: an escaped `+` (`\u002B`, what `System.Text.Json` writes by default) is not base64 to it. → `OcrWriter` writes it unescaped.
- `--update-from-json` writes only what the new trailer leads to: an object set to null is gone with every mention of it, a stream given without data keeps its own, and a trailer given without `/Size` makes a damaged file. It encrypts the result when the trailer keeps `/Encrypt` and `/ID`. → `RedactionWriter`.
- `--remove-structure` removes the structure tree of the whole document. → Not used; a deleted page's structure element remains (accepted limitation).
- qpdf starts no child process. → `ActiveProcessLimit = 1` costs nothing. qpdf is in the Job Object from its creation, so the job refuses any child process from its first instruction. Starting it and then assigning it would leave it without limits until the assignment; .NET `Process.Start` cannot name a job, hence `QpdfProcess` and its own command-line quoting (the C runtime rules).

### WebView2 and Chromium

- Chromium rounds the paper of `PrintToPdf` to whole CSS pixels (594.96 pt for 595.32). → The new text is placed by its own box, not centred by the overlay (F24).
- `WebResourceRequested` is not raised for virtual host mappings, and the viewer refuses a `file` parameter from another origin. → The host serves each tab's origin itself.
- Chromium reuses a renderer for the same site under memory pressure. → One origin per tab, so tabs never share a renderer.
- `WebResourceRequested` does not see WebSocket, WebTransport or WebRTC. → CSP `connect-src 'self'`, host resolver and proxy arguments, and the WebRTC IP handling policy.
- The injected script and its constructed style sheets are not subject to the page's CSP. → The theme sheet is adopted from `bridge.js`; no theme file is served.
- `postMessageWithAdditionalObjects` attaches a `CoreWebView2File` with the real path only for a file given by the user; a `File` built by a script is refused in the page. → This is the only path exception of S1.
- In windowed hosting, a drop on the document reaches Chromium, not the host. → Page drops go through `bridge.js` and `filesDropped`.
- `AcceleratorKeyPressed` is synchronous: a dialog or an outgoing COM call inside it fails. → Shortcuts are marked handled at once and run later with `BeginInvoke`.
- After a browser crash, `ProcessFailed` and `BrowserProcessExited` come in no guaranteed order. → Recovery starts on `ProcessFailed` and waits for `BrowserProcessExited` (at most 10 s) before recreating the environment.
- Chromium reports a hung renderer (`RenderProcessUnresponsive`) only for input sent to the page and not acknowledged within 15 s, only while the page is visible and no DevTools session is attached to it. WebView2 158 raises it once per hang, however long input goes on; a navigation of a hung page raises it too. → After a report, the host asks the page for a script result (`ExecuteScriptAsync`), and each 5 s without an answer counts as one more report: the "Wait / Reload" banner appears from the second, comes back after Wait, and goes once the page answers (F2). Tests that need a real hang drop their CDP connection first, then post mouse messages to the page window.
- A hung renderer keeps running after `Navigate`, `Reload` and `Stop`, and `Page.crash` or `Runtime.terminateExecution` sent with `CallDevToolsProtocolMethodAsync` gets no answer; closing the tab's controller ends it. Closing the only controller before creating the next one on the same environment does not end the browser process. → Any reload of a hung tab (Reload, or a page operation of F21) gives the tab a new WebView2 on the same environment (`DocumentTab.RecreateAsync`), without looking up its process. While that WebView2 is not wired, the end of the browser process (kind `Failed`, or the creation failing because the process is gone) is taken from the environment as an engine stop.
- The environment's language is fixed per browser process. → A language change needs a restart (L10N).
- `WEBVIEW2_*` environment variables can open a debugging port. → They are cleared before the environment is created (S4).
- `--remote-debugging-port` listens on 127.0.0.1 only by default. → Test mode does not pass an address; a test checks it.
- `<link rel="preconnect">` opens a socket without a request: no `WebResourceRequested`, no CSP. → The host resolver and proxy arguments of the environment are what stop it (F31; a test with a server on this PC sees a connection only without them).
- `PrintToPdf` prints a picture that did not load as Chromium's own 14×16 icon. → Remote pictures of an HTML page show as that icon in its PDF (F31).
- `PrintToPdf` keeps a picture at its full size whatever its size on the page, even drawn at 1×1 px or covered. → A page reaches only the files at the top of its folder and in the `…_files` folders there: a page received by mail cannot carry other files of a shared folder into the PDF the user sends back (F31).
- At 125 % scaling, Chromium rounds borders down to whole device pixels (a 1 px border reads `0.8px`). → Menu tests measure borders in device pixels.
- Chromium's wheel sends 100 px of `deltaY` per notch in pixel mode. → F17 counts a notch as 100 px accumulated at the edge.
- A Playwright `WaitForFunctionAsync` expression is evaluated with `eval`, which the CSP forbids. → Tests pass functions.
- CDP key events never reach the host's accelerator path in the hidden test window. → Tests that need real keys run only with `-Visible`.
- The two WebView2 managed DLLs are unsigned in the NuGet package. → The package signature check exempts them by name; the lock file's content hash covers them.

- A file picker and full screen need a recent click of the user in the page; a click on a native button is none. → `Runtime.evaluate` with `userGesture` (`DocumentTab.RunInPageAsClickAsync`), for these two commands of the ribbon only, with no text from a document. The hang report still comes afterwards (E-F29-25).
- WebView2 grants full screen to the page of a window on a screen only, and then fills its own control, not the screen. → The window takes the screen (`MainForm.SetFullScreen`); the hidden test window checks the request and the window's part apart.

### WinForms and .NET

- Until its window handle exists, a control reports the DPI of the first screen, not of the one it will be on, and no DPI event follows. → `TabStrip` and the ribbon take their height again in `OnHandleCreated`.
- A `ToolStrip` takes another `LayoutEngine`, and shows the items whose bounds meet its client area. → The ribbon places its items itself (`RibbonStrip.Place`) and keeps the keyboard, accessibility and click behaviour of a `ToolStrip`, which never takes the focus from the document on a click.
- A `ToolStripDropDownMenu` computes its width from texts alone and truncates widened items. → `GraphiteRenderer.StyleDropDown` lays out every menu itself.
- Windows' `MessageBox` and `TaskDialog` stay light in a dark WinForms application. → `MessageBoxPrompt` shows `GraphiteMessageForm` (a title when the text starts with one line and an empty line, Enter = the safe choice, Esc and the close box dismiss, Ctrl+C copies); Windows' own box only when that one cannot be shown (F18). The file dialogs, Windows' warning before a permanent deletion and the installer's message stay Windows' own.
- `Control.ShowFocusCues` is protected. → `GraphiteButtons` reads the same state with `WM_QUERYUISTATE` to draw the focus ring (F18).
- A `ToolStrip` answers `WM_MOUSEACTIVATE` with "activate and eat", losing the first click on an inactive window. → `ClickThroughToolStrip`.
- `Application.SetColorMode(Dark)` may create a window handle, and it applies Windows' dark colours, not the theme's. → It runs after `SetUnhandledExceptionMode` and `ApplicationConfiguration.Initialize()`, and every surface gets explicit theme colours.
- A file dialog with `InitialDirectory` imposes that folder; without a `ClientGuid`, Windows keeps one last-folder state per process. → Each dialog purpose has a fixed `ClientGuid`; PDF open and save share one (F13).
- `ShortcutKeys` on a menu item makes the `ToolStrip` handle the key itself. → Shortcuts are only displayed; one key path.
- WinForms does not pass a drop on a child control to its parent. → Native panels register every child (`FileDrops`).
- `ShowInTaskbar = false` gives the form an owner window that `Process.MainWindowHandle` cannot find. → The hidden test window uses `WS_EX_TOOLWINDOW`.
- The task dialog has no dark theme. → Message boxes follow Windows, not the theme.
- The SDK appends the HEAD hash to `InformationalVersion` even for a modified tree. → `Directory.Build.targets` marks it `.dirty`, or removes it when git is unavailable (F22).
- The WebView2 package references a WPF assembly (`WindowsBase` conflict). → `Directory.Build.targets` removes the reference.
- `DOTNET_ROOT` has no effect on a self-contained exe.

### Windows

- `ReplaceFile` without a backup name can leave the original deleted (error 1176); it keeps the original's creation date, ACLs and named streams. → `SafeFileWriter` always passes a backup name.
- Pipe names are machine-wide, unlike `Local\` mutexes, and a non-elevated process cannot open an elevated process's mutex. → Names include the user SID, the session and the elevation.
- A pipe alone has a race between server instances; a PID file can go stale; an abandoned mutex is acquirable. → Named mutex as the authority, named pipe as the channel.
- The process started by Explorer has the foreground right; the running instance does not. → The client calls `AllowSetForegroundWindow` for the primary.
- `DWMWA_CAPTION_COLOR` and the related attributes exist on Windows 11 only, and the caption colour cannot be read back. → Failures are logged; tests check the title bar by capture.
- `IFileOperation` can warn when a file would be destroyed instead of recycled; `SHFileOperation` is deprecated. → Signatures are deleted with `IFileOperation` and `FOF_WANTNUKEWARNING`.
- Killing a process before the WebView2 processes whose windows are children of its window leaks session GPU memory (charged to `csrss.exe`) until sign-out. → Test apps are stopped leaves first (`ProcessTree.Kill`), never with `Process.Kill(entireProcessTree: true)`.
- `Windows.Media.Ocr` reads only the languages whose "optical character recognition" feature is installed (an administrator adds it); with another language it gives wrong accents rather than an error. A page on its side or upside down is no error either: it gives stray letters, or as many words as there are, all wrong, often with an angle. → `OcrReader` compares the four directions when a page has few common short words, by how regular its words and numbers look (374 of 376 real pages the right way up), picks the language by those words, and says when it is not installed.
- It says how far the text leans, and its boxes are those of the picture straightened around its centre. → `OcrLayout` turns them back.
- A downloaded, unsigned exe may be blocked by SmartScreen or Defender. → `update.ps1` runs `Unblock-File` on the extracted files.

## Alternatives considered

Rejected options, so that they are not proposed again without new information:

- Tauri: needs MSVC and the Windows SDK. Electron: ships its own Chromium, whose security fixes would be ours to apply. Wails: v3 long in alpha.
- A native PDFium or MuPDF engine: C++ without isolation, and rebuilding a reader's features.
- MuPDF.js to flatten inside the renderer: negligible gain over qpdf.
- .NET Framework 4.8.1: frozen platform. Framework-dependent deployment: replaced by self-contained, so target PCs need no install or administrator rights; the cost is a new package for each .NET security release. Trimming and single-file publish: not used.
- `file://` or `SetVirtualHostNameToFolderMapping` for pdf.js: no `WebResourceRequested`, no CSP header, no per-request checks.
- Showing an HTML file as a live page in a tab (F31): a second kind of tab, and it would not show where the pages of its PDF break; its preview is the PDF itself, with every tool of a PDF.
- One WebView2 environment per tab (to survive a browser crash): one browser process per tab, slower startup.
- Ending a hung renderer by its process ID, found through the frames of `GetProcessExtendedInfosAsync`, or with DevTools `Page.crash`: the controller's close needs neither (see the dependency facts).
- Range requests for the document: they do not reduce the worker's memory and would allow mixing two versions of a file in one save.
- pdf.js's signature tool; shrinking the image in the host to set its size (low-resolution signature).
- Detecting unflattenable free text at save time: it would need PDF parsing in the host or text excerpts in the bridge.
- Checking every opened document for markup annotations with qpdf: it would run qpdf on every open; pdf.js's public API does it in the renderer.
- pdf.js page rebuild (`extractPages`), "save with pdf.js then reorder with qpdf", `qpdf --empty`, `qpdf --remove-structure`: see the dependency facts.
- qpdf default options for the cleaner: they recompress streams and change content.
- Single instance by PID file or pipe alone; `TabControl` (no close button); composition hosting to get drop events; a replacement context menu.
- UI Automation to drive native dialogs in tests: fragile; the test-mode DLL scripts them instead.
- Ending the shutdown agreement on activation of the window or on user input: Windows may activate the window while other applications close during the very shutdown agreed to, and input in a document goes to the WebView2 browser process, not to the window. Reading `SM_SHUTTINGDOWN`: undocumented timing.
- Tesseract for F27: 2 to 15 MB of trained data for each language, and native binaries to pin, sandbox and update. Not measured: Windows finds 93 to 99.7 % of the words of office scans. The .NET projection of the Windows SDK to call Windows: 25 MB and another target framework for five classes (`WindowsOcrInterop` declares them).
- Recognised text stretched to its width (`Tz`), as other tools write it, or in a Type 3 font: see the pdf.js facts and `InvisibleFont`.
- Redaction by removing the marked text commands, or the pixels of the marked pictures: it needs a PDF engine that understands every font and picture format, and what it misses stays in a page that looks redacted. Redaction over the document itself: what is blacked out cannot be brought back, and one save would destroy the only original. Counting on qpdf to cut down shared resources (`--pages` does it by itself): fonts and pictures only, not patterns, masks, colours or hidden texts, and it gives up on a page that names something missing, without saying so. `--remove-info`, `--remove-metadata`: they take the sensitivity labels too, and leave what they do not know.
- For the ribbon (F29): drawn in the page, with pdf.js's own buttons moved into it: none without a document, and gone while a page loads or hangs. A WebView2 of its own: another renderer, and a bar that appears late. Windows' Ribbon framework: its own colours, not the theme's. A third-party control: unsigned binaries in the package.
- Test frameworks MSTest, TUnit and NUnit (xUnit v3 chosen); FluentAssertions (commercial licence).

## Build, dependencies and packaging

- `build.ps1` (Windows PowerShell 5.1) is the only entry point: `restore`, `build`, `test`, `publish`, `package`, `test-e2e`, `test-all`, `run`, `clean`. It reads the product name from `Directory.Build.props`. Node is not needed.
- `deps.json` pins pdf.js (release zip and SHA-256, shipped languages), qpdf (official zip, SHA-256 of the zip and of each extracted file, including the Microsoft C++ runtime DLLs of the release) and mutool (test oracle only, never shipped). NuGet versions are central (`Directory.Packages.props`) and locked by `packages.lock.json` in every project; restore runs in locked mode.
- `src/` builds with warnings as errors; deterministic builds with `PathMap`, so no machine path reaches the binaries.
- `publish` makes a self-contained, ReadyToRun `win-x64` folder and fails on any test-mode file, any `.pdb` or `.xml` file anywhere in the folder, or a shipped DLL or exe without a valid Microsoft signature (except VersoPDF's own files, the hash-pinned qpdf and the two WebView2 managed DLLs). `package` zips it and checks the zip again.
- `package` (D2) makes no zip while a shipped dependency has a known vulnerability (`eng/DependencyCheck.ps1`, about five requests, each bounded to 10 s, body included). It first checks that `artifacts/app` holds what `deps.json` pins: the qpdf files by hash, and pdf.js by the manifest's version and zip hash, then every file under `web/pdfjs` against the manifest (no file missing, changed or unlisted; about 0.3 s for 290 files). Before `test` and `publish`, `artifacts/qpdf` is checked against `deps.json` too. pdf.js and qpdf: the published security advisories of their GitHub repositories (`/repos/{owner}/{repo}/security-advisories`), each page a JSON array (an empty body is a check not done, `[]` is no advisory). Every vulnerability entry is matched against the shipped version, whatever its package name: the vulnerable range decides; a range without an upper bound is closed by a patched version inside it (GitHub's reviewed record of pdf.js's GHSA-hq66-cqwq-w95j reads `>= 5.6.83, < 6.2.108` where the repository says `>= 5.6.83`, patched `6.2.108`); with several, the highest. A range or patched list it cannot read, or an advisory without entries, counts as affecting the version: it blocks the release and no switch bypasses it. Withdrawn advisories are ignored. Pages read before a failed page are still evaluated. The .NET runtime: Microsoft's `releases.json` of its channel; a newer stable runtime from a release marked `security`, or a channel out of support, fails. A newer release without an advisory or security fix, and a failed latest-release lookup, are only messages. A shipped version that is not a dotted numeric version stops the check. A check that cannot be done (network, HTTP error, rate limit, unexpected answer) fails too, unless `-AllowUncheckedDependencies` is given, which prints a warning; the switch never lets a known vulnerability through. A refusal leaves no zip of the version, not even an earlier one. `test-all` runs `package` before the end-to-end tests, so it needs the network and runs no end-to-end test while a shipped dependency has a known vulnerability. A security fix released without an advisory is not seen.
- `update.ps1` (D1) installs a zip on any PC: SHA-256 checked before extraction (skipping it must be explicit), no registry change, no administrator rights, previous version kept next to the target, a per-user Start-menu shortcut. It refuses a zip that contains the test-mode assembly; it replaces an existing folder only if it holds `VersoPDF.exe` and nothing but the files the package installs (licence files included), and refuses drive roots, personal, system and application data folders. `-Target` is checked in one spelling, without a trailing separator, so the folder checks, the detection of the app running from the target or from `.previous` (both are renamed; either stops the update before any change) and the derived folders do not depend on how it was written. The swap is made of atomic directory renames (`Move-Item` moves file by file when one file is in use, which would split the installation); the old `.previous` is only set aside until the new version is in place, and any failure puts back every folder that was moved (a rename that failed moved nothing). The shortcut is a convenience: when it cannot be written, the update still succeeds with a warning (`-NoShortcut` leaves it alone).

## Tests

- Layers: unit tests of host logic (`tests/VersoPdf.Tests`, including `U-PJ-*` canaries on the restored pdf.js files); integration tests with the real qpdf and mutool (`tests/VersoPdf.IntegrationTests`); end-to-end tests of the published exe driven through CDP with Playwright (`tests/VersoPdf.E2E`); a helper exe that fakes qpdf and process trees (`tests/VersoPdf.TestHelper`). `build.ps1 test` runs unit and integration tests; `build.ps1 test-e2e` runs the end-to-end tests.
- End-to-end tests run the published exe in test mode: `build.ps1 test-e2e` copies the published folder and adds `VersoPDF.TestMode.dll` to that copy only. The DLL opens the CDP port, answers native dialogs from a script and reports state over a pipe limited to the current user. Each test isolates its data root, instance scope and port, waits for reported states rather than fixed delays, and never touches the user's real data unless the opt-in production tests are requested.
- Test IDs: `<layer>-<area>-<number>`, layer `U`, `I` or `E`, area a requirement (`F21`, `S4`) or a component (for example `SW` safe writer, `QP` qpdf runner, `PJ` pdf.js canaries); tests are named after the behaviour they assert. Most tests carry a `Req` trait and an ID in their name; the exceptions are the product-name and migration tests (`RenameTests`), the snapshot of the delivered exe (`ProductionSnapshotTests`), the test harness's self-checks (`ProcessTreeTests`), and a few functional tests named in the `bridge.js` list without an ID.
- Oracles: remaining annotations are counted in qpdf JSON (a rendering alone proves nothing: MuPDF draws free text without appearance by itself); renderings are compared with `mutool` within 2 grey levels; F14 is counted on the raw saved bytes, never on a rewritten copy.
- Tests assert requirements: a test is never changed to make it pass; a conflict between a test and the code is reported and decided.
- Not automated (manual checks): Explorer double-click with VersoPDF as the default reader, multi-monitor setups with different DPI, real printing, real keys and wheel, on-screen menu corners and shadows, high contrast, sync-client folders, Windows shutdown with unsaved changes.
