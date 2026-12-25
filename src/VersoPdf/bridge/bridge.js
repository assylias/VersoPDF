// Bridge. Injected by the host with AddScriptToExecuteOnDocumentCreatedAsync;
// no pdf.js file is modified. This file is a function expression: the host appends "(<config JSON>);".
// Displays no text. Never sends a path: the host knows which tab spoke.
//
// pdf.js internals used, each covered by a test that fails if pdf.js changes it (E-PJ/U-PJ canary or the functional test named):
//  1. PDFViewerApplication.initializedPromise                          E-PJ-01
//  2. PDFViewerApplication.pdfDocument (public PDFDocumentProxy: saveDocument, getData, annotationStorage)
//                                                                      E-PJ-02, E-F5-01
//  3. PDFViewerApplication.eventBus, events documentloaded, documenterror, documentinit, pagechanging, scrollmodechanged,
//     spreadmodechanged, sidebarviewchanged, scalechanging, annotationeditoruimanager, pagerendered (F21: the annotation scan waits
//     for the first page drawn)
//                                                                      E-PJ-03, F11 tests, Malformed_pdf_puts_the_tab_in_failed_state
//  4. annotationStorage.onSetModified, chained after the viewer's own callback: first change after a save (forms included)
//                                                                      E-PJ-04 / E-F5-07
// 11. annotationStorage.serializable (map of what saveDocument writes): every later change (move, resize, retype, recolour,
//     strokes) is found by comparing a view-independent hash of it with the one of the last saved bytes (pdf.js only reports
//     the first change after a save; its own hash includes an ink rect that changes with the zoom)
//                                                                      SaveRegressionTests (drag / retype after save)
// 12. eventBus "editingstateschanged" details.hasSelectedEditor: a tool change with a selected editor is not a default (F11)  E-PJ-17
// 13. Toolbar inputs editorFreeTextFontSize/Color, editorInkColor/Thickness and eventBus "annotationeditormodechanged" {mode}:
//     F11 tool defaults are shown in the inputs at load and given to pdf.js through them when the tool is first turned on
//     (its editor classes are initialised only then; no option exists)  F11_view_and_tool_preferences...
// 14. FreeTextEditor keyboard shortcut Ctrl+Enter (commitOrRemove) on the editor's contenteditable: commits the text being
//     typed before a save; focusout is not used, pdf.js ignores it after a window blur  E-F5-08
//  5. eventBus "switchannotationeditorparams" {type, value}: tool defaults (no editor selected) and their changes
//                                                                      E-PJ-05, F11_view_and_tool_preferences...
//  6. Signature (F7): eventBus "switchannotationeditormode" {mode: STAMP} then "switchannotationeditorparams" {type: CREATE,
//     value: {bitmapUrl}} (pdfjsLib.AnnotationEditorType / AnnotationEditorParamsType); the new StampEditor is found in
//     annotationStorage (editor id, div) and resized around its centre (x, y, width, height, rotation, pageDimensions, setDims,
//     fixAndSetPosition): no option sets the size of an inserted image. Before CREATE, the current page's editor layer
//     (DOM ".page[data-page-number=n] .annotationEditorLayer") must exist: a CREATE sent earlier is silently lost
//                                                                      E-F7-01, E-F14-01/02
//  7. Toolbar ids secondaryOpenFile, downloadButton, secondaryDownload, viewBookmark (hidden)  E-PJ-07
//  8. PDFViewerApplication.pdfLoadingTask (public PDFDocumentLoadingTask), read on documenterror to tell
//     an invalid PDF from other failures                               Malformed_pdf_puts_the_tab_in_failed_state
//  9. pdf.js's open paths: Ctrl+O in the page -> "openfile" -> #fileInput.click(), and #viewsManagerAddFilePicker.
//     Refused by id, and every file picker whose accept is not image-only is refused; image pickers ("Add image")
//     stay allowed (the host opens documents)  E-F2-02
// 10. PDFViewerApplication.page = n: reopen at the last page read (F11; no official option takes a page after load)
//                                                                      F11_document_reopens_at_the_last_page_read...
//     eventBus "pagesloaded" and pdfViewer.scrollPageIntoView({pageNumber}): a page shown before every page has its size is
//     shown again then, unless the user moved the view meanwhile (F21)  E-F21-39, E-F21-42
// 15. PDFViewerApplication.pdfViewer: scrollMode, isInPresentationMode, isChangingPresentationMode, container, nextPage(),
//     previousPage(): F17, the wheel turns the page in "page" scroll mode (no option does)  E-PJ-08, E-F17-01
//     focus(), update(): F3, Ctrl+Home and Ctrl+End (update() records the place a resize zooms back to)  E-F3-01, E-F3-06
// 16. F18 Graphite: the host's sheet (config.themeCss, ThemeCss.cs) redefines pdf.js CSS variables on :root, #viewsManager and
//     the .editToolbar of annotation editors, plus accent-color on .editorParamsSlider and an outline on
//     .toolbarButton:focus-visible; menus: .popupMenu > button; F21: --status-undo-bg, --status-waiting-bg, --image-dragging-placeholder-bg,
//     --views-text-color on #viewsManager; all in @media (forced-colors: none); with the official viewerCssTheme = 2
//                                                                      U-PJ-09, E-PJ-09, E-F18-03
// 17. F21: PDFViewerApplication.pdfDocument.pagesMapper: getMapping() (source page of each position; null/undefined unchanged),
//     pagesNumber (the number of pages shown; PDFViewerApplication.pagesCount stays pdfDocument.numPages after a paste), and the
//     PDFViewerApplication.page getter (insertion point):
//     the only source of the order shown (no public API); also in the "modified" hash  E-PJ-10, U-PJ-10
// 18. F21: eventBus "pagesedited" (move, delete, cut, copy, paste, cancelCopy, cancelDelete, cleanSavedData): a change of pages
//     happened (check(), pagesState)                                    E-PJ-11
// 19. F21: DOM of the pages panel: #viewsManager, #thumbnailsView, .thumbnail[page-number] > input[type=checkbox],
//     .thumbnailImageContainer, .thumbnailPasteButton, #viewsManagerStatusActionButton, #viewsManagerStatusActionCopy/Delete/Cut/Export,
//     #viewsManagerAddFileButton; pdf.js starts dragging a thumbnail after 5 px of pointermove, listened on #thumbnailsView: guards,
//     exported selection, "+" and "Export selected…" taken over        E-PJ-12, U-PJ-10
// 20. F21: an editor is a value of annotationStorage with a serialize method (an AnnotationEditor), unlike form values: an unsaved
//     annotation makes the document "annotated"                        E-PJ-13
// 21. F21: tool buttons #editorFreeTextButton, #editorInkButton, #editorStampButton, #editorHighlightButton, #editorSignatureButton
//     and form fields .annotationLayer :is(input, textarea, select): unavailable while page changes are not saved  E-PJ-14
// 22. F21: pdf.js's password dialog #passwordDialog (its open attribute): an open-password document, whose pages qpdf cannot
//     rewrite (page tools: none, reason password)                       E-PJ-15
// 23. F23 document scrollbar in "page" scroll mode: there, pdfViewer.container holds only the page or spread shown, as
//     #viewer > .page[data-page-number] or #viewer > .spread > .page[data-page-number]; #mainContainer and --toolbar-height
//     (the bar covers the container's scrollbar gutter); the class .pdfPresentationMode of #viewerContainer; the page-label rule
//     of PDFViewerApplication._initializePageLabels
//     (reproduced, with the public getPageLabels() and the option disablePageLabels); eventBus "presentationmodechanged";
//     plus internals 10 and 15                                          E-PJ-16
// 25. F24: #editorModeButtons, the group of annotation tools, gets the "Edit text" button; textedit.js uses the public API
//     (getPage, getTextContent, render, getDocument), pdfViewer.getPageView(i).viewport/div/pdfPage, pdfViewer.container, the
//     .textLayer class and page.commonObjs (bold, italic and fallback name of a font)                        E-F24-01
//     Turned on, the mode turns the annotation tool off: eventBus "switchannotationeditormode" {mode: NONE}  E-F29-34
// 26. F21 rotation: #viewsManagerStatusActionOptions, the "Manage" menu, gets two items, styled as pdf.js's own (class noIcon) and
//     enabled with its "Export selected…" (both need a selection only). pdf.js moves through a fixed list of items: the arrow keys,
//     Home and End are handled here                                     E-PJ-19
//     Opened with no page ticked, the menu acts on the page shown, ticked while it is open: open when the aria-expanded of
//     #viewsManagerStatusActionButton is "true" (pdf.js's Menu); the keys that open it are pdf.js's own   E-F21-40
// 27. F25: #documentProperties, in the "»" menu, gets "Combine files…" before it (classes toolbarButton and labeled, as its own items);
//     PDFViewerApplication.secondaryToolbar.close() closes the menu     E-PJ-20
// 28. F26: #documentProperties, in the "»" menu, gets "Password protection…" before it (classes toolbarButton and labeled, as its own
//     items); PDFViewerApplication.secondaryToolbar.close() closes the menu  E-PJ-21
// 29. F4 comments: #commentManagerDialog with #commentManagerTextInput and #commentManagerSaveButton (enabled when the text typed
//     differs), and the popup {contents, rect} of a serialized annotation, whose rect follows the zoom (drawings)  E-PJ-22, E-F5-22
//     pdfjsLib.AnnotationLayer, its property _commentManager: with one, the layer shows saved comments without their author, a reply
//     in place of the comment it answers, and no sticky note. Kept empty, so that they are shown as without comments; the editors have
//     their own. #editorComment (the list of comments: no author, no sticky note) is hidden for the same reason  E-F4-09
// 30. F27: #documentProperties, in the "»" menu, gets "Recognise text (OCR)" before it (classes toolbarButton and labeled, as its own
//     items); PDFViewerApplication.secondaryToolbar.close() closes the menu; render() with the
//     intent "print" does not wait for animation frames (none come in a hidden tab)  E-PJ-23
// 31. F28: #documentProperties, in the "»" menu, gets "Redact" before it (classes toolbarButton and labeled, as its own items);
//     PDFViewerApplication.secondaryToolbar.close(); redact.js, injected at its first use: the public API (getPage, render, getTextContent,
//     getAnnotations, getDocument), pdfViewer.getPageView(i).viewport/div/id, #viewer .page[data-page-number], eventBus "pagerendered",
//     "scalechanging", "rotationchanging" and "switchannotationeditormode" {mode: NONE}, #editorModeButtons, #printButton and
//     #secondaryPrint (dimmed), window.print (as pdf.js replaces it: refused while marking), pdfViewer.optionalContentConfigPromise (the
//     layers shown); render() with the intent "print" does not wait for animation frames (none come in a hidden tab), and draws an
//     annotation whose entry in annotationStorage has noPrint false  E-PJ-24, E-F28-01, E-F28-17, E-F28-18
// 32. F29, ribbon.js, injected with the window's ribbon: #toolbarContainer, #secondaryToolbar, .editorParamsToolbar and #findbar (hidden or
//     placed by a sheet), --toolbar-height 0; the buttons pressed for a command (annotation tools, "Manage" menu, "+", #printButton,
//     #documentProperties, #viewsManagerStatusUndoButton, .thumbnailPasteButton); PDFViewerApplication.viewsManager (isOpen, active, switchView,
//     close), findBar.open(), pdfCursorTools.activeTool, pdfViewer.currentScale and currentScaleValue; eventBus "editingaction" {name: undo,
//     redo, highlightSelection, commentSelection}, "switchcursortool", "switchscrollmode", "switchspreadmode", "zoomin", "zoomout",
//     "firstpage", "previouspage", "nextpage", "rotatecw", "rotateccw", "presentationmode", "cursortoolchanged"; details of
//     "editingstateschanged" (hasSomethingToUndo, hasSomethingToRedo, hasSelectedEditor)   E-PJ-25
//     F21 pages menu: "contextmenu" on #thumbnailsView .thumbnail[page-number] and its box, PDFViewerApplication.page = n  E-F21-47, E-F21-48
// 24. F4: the contenteditable of a .freeTextEditor (a free text in edition) inside #viewer, pdf.js's window "resize" listener, and
//     pdfViewer.update() (draws the visible pages)                      E-F4-05, E-F4-07
(config => {
  "use strict";
  if (window.top !== window || location.pathname !== "/pdfjs/web/viewer.html") return;
  const webview = window.chrome.webview;
  const post = msg => webview.postMessage({ v: 1, ...msg });
  const prefs = config.prefs ?? {};

  // F12 (S1): files dropped on the page open in tabs. Window capture listeners run before pdf.js's own drop handlers,
  // which would replace the tab's document with a dropped PDF. Images alone stay with pdf.js (image annotation, F4); a drop
  // without files (text, link) is left alone. The files go to the host as File objects attached by WebView2, never as a name.
  // Decided on the file items only: images alone stay with pdf.js even when the drag also carries text (a link, a name).
  const hostTakes = dt => {
    const files = dt ? [...dt.items].filter(i => i.kind === "file") : [];
    return files.length > 0 && !files.every(i => i.type.startsWith("image/"));
  };
  // F21: pdf.js would insert files dropped on the pages panel as pages (its own merge): PDFs follow F12 (a tab),
  // images are refused there; images on the document are annotations, refused while page changes are not saved (annotateLocked).
  let annotateLocked = true; // until the host's first pagesPolicy of this load (F21)
  const hasFiles = dt => !!dt && [...dt.items].some(i => i.kind === "file");
  const inPanel = target => target instanceof Element && target.closest("#viewsManager") !== null;
  const refuseDrop = e => hasFiles(e.dataTransfer) && (inPanel(e.target) || annotateLocked);
  window.addEventListener("dragenter", e => {
    if (hasFiles(e.dataTransfer) && inPanel(e.target)) e.stopImmediatePropagation(); // pdf.js's merge drop zone never arms
  }, true);
  window.addEventListener("dragover", e => {
    if (!hostTakes(e.dataTransfer)) {
      if (!refuseDrop(e)) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      e.dataTransfer.dropEffect = "none";
      return;
    }
    e.preventDefault();
    e.stopImmediatePropagation();
    e.dataTransfer.dropEffect = "copy";
  }, true);
  window.addEventListener("drop", e => {
    if (!hostTakes(e.dataTransfer)) {
      if (!refuseDrop(e)) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      return;
    }
    e.preventDefault();
    e.stopImmediatePropagation();
    // Folders are left out (WebView2 cannot attach them); the host's bound is 100 files (DroppedFiles.MaxFiles).
    // dataTransfer.files lists the file items in the same order (HTML drag and drop model).
    const fileItems = [...e.dataTransfer.items].filter(i => i.kind === "file");
    const files = [...e.dataTransfer.files].filter((f, n) => !fileItems[n]?.webkitGetAsEntry()?.isDirectory).slice(0, 100);
    if (files.length === 0) return;
    try {
      webview.postMessageWithAdditionalObjects({ v: 1, type: "filesDropped" }, files);
    } catch {
      // A file WebView2 refuses (a virtual file with no path on disk): the whole post fails and nothing reaches the host.
    }
  }, true);

  // F4 (internal 24): a resize of the page (a banner of the host, the window) makes pdf.js set a fitted zoom again, which closes the
  // free text being typed, even at the same scale. While one is open, the visible pages are drawn and the resize waits.
  const typingFreeText = () => document.querySelector('.freeTextEditor [contenteditable="true"]') !== null;
  // F4 (internal 29): a comment being typed, not yet in its annotation.
  const commentSave = () => {
    const save = document.getElementById("commentManagerSaveButton");
    return document.getElementById("commentManagerDialog")?.open && save && !save.disabled ? save : null;
  };
  const typing = () => typingFreeText() || commentSave() !== null;
  const ResizeDelayMs = 250; // the click that closes a free text may open another: the page does not move under it
  let lateResize = null;
  const resizeWhenTyped = () => {
    if (lateResize) return;
    lateResize = new MutationObserver(() => {
      if (typingFreeText()) return;
      lateResize.disconnect();
      lateResize = null;
      setTimeout(() => window.dispatchEvent(new Event("resize")), ResizeDelayMs);
    });
    lateResize.observe(document.getElementById("viewer"), { attributes: true, attributeFilter: ["contenteditable"], childList: true, subtree: true });
  };
  window.addEventListener("resize", e => {
    if (!typingFreeText()) return;
    e.stopImmediatePropagation();
    window.PDFViewerApplication.pdfViewer.update();
    resizeWhenTyped();
  }, true);

  // Opening and saving belong to the host.
  const sheet = new CSSStyleSheet();
  // F21 (internals 19, 21): unavailable page and annotation tools look dimmed; no pointer-events: none, the click must reach the
  // guards below so that the host explains why (banner).
  const pagesSelect = "#viewsManagerAddFileButton,#viewsManagerStatusActionCopy,#viewsManagerStatusActionCut,#viewsManagerStatusActionDelete";
  const pagesNone = pagesSelect + ",#viewsManagerStatusActionButton,.thumbnail>input[type=checkbox]";
  const toolButtons = "#editorFreeTextButton,#editorInkButton,#editorStampButton,#editorHighlightButton,#editorSignatureButton";
  sheet.replaceSync("#secondaryOpenFile,#downloadButton,#secondaryDownload,#viewBookmark,#editorComment{display:none!important}"
    + `html[data-verso-pages="select"] :is(${pagesSelect}),html[data-verso-pages="none"] :is(${pagesNone}),`
    + `html[data-verso-annotate="locked"] :is(${toolButtons}){opacity:0.4!important;cursor:not-allowed!important}`
    // A page operation of the host in progress (F21): everything waits.
    + `html[data-verso-busy="true"] :is(#viewerContainer,#viewsManager,#editorModeButtons){cursor:progress!important}`
    + `html[data-verso-busy="true"] :is(#thumbnailsView,#viewsManagerStatus,#editorModeButtons){opacity:0.6!important}`
    // F24: the "Edit text" button, drawn like pdf.js's own: a T and a pencil.
    + "#versoEditText::before{-webkit-mask-image:var(--verso-edit-text);mask-image:var(--verso-edit-text)}"
    + `#versoEditText{--verso-edit-text:url("data:image/svg+xml,${encodeURIComponent("<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16' fill='none' stroke='black' stroke-width='1.4' stroke-linecap='round' stroke-linejoin='round'><path d='M2 4.5V3h8v1.5M6 3v9M4.5 12h3'/><path d='M9.5 13.5l.6-2.2 4-4 1.6 1.6-4 4z'/></svg>")}")}`
    // F4 (internal 29): the panel of the tool in use would cover the comment shown near it, with its Edit and Delete buttons.
    + "body:has(#commentPopup.selected:not(.hidden)) .editorParamsToolbar{display:none}"
    // F28: the icon of "Redact", drawn like pdf.js's own: a page with lines, one of them blacked out.
    + "#versoRedact::before{-webkit-mask-image:var(--verso-redact);mask-image:var(--verso-redact)}"
    + `#versoRedact{--verso-redact:url("data:image/svg+xml,${encodeURIComponent("<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16' fill='none' stroke='black' stroke-width='1.3' stroke-linecap='round' stroke-linejoin='round'><path d='M3 1.5h10v13h-10zM5.5 4.5h5M5.5 11.5h5'/><path d='M5 6.4h6v2.6h-6z' fill='black'/></svg>")}")}`
    // F23 (internal 23): the document scrollbar of "page" scroll mode, over the container's scrollbar gutter (kept in this mode);
    // neutral colours here, Graphite's in the host's sheet, system colours in Windows high contrast.
    + "html[data-verso-docbar] #viewerContainer:not(.pdfPresentationMode){scrollbar-gutter:stable}"
    + "#versoDocBar{position:absolute;inset-block:var(--toolbar-height) 0;inset-inline-end:0;width:15px;z-index:1;"
    + "touch-action:none;user-select:none;cursor:default;background-color:color-mix(in srgb,CanvasText 6%,Canvas)}"
    + "#versoDocBarThumb{position:absolute;top:0;inset-inline:3px;border-radius:999px;"
    + "background-color:color-mix(in srgb,CanvasText 45%,Canvas)}"
    + "#versoDocBarBubble{position:absolute;z-index:1;transform:translateY(-50%);padding:4px 8px;border-radius:4px;"
    + "font:message-box;font-size:12px;font-variant-numeric:tabular-nums;white-space:nowrap;max-width:240px;overflow:hidden;"
    + "text-overflow:ellipsis;pointer-events:none;background-color:Canvas;color:CanvasText;border:1px solid CanvasText}"
    // F25: the icon of "Combine files…", drawn like pdf.js's own.
    + "#versoCombine::before{-webkit-mask-image:var(--verso-combine);mask-image:var(--verso-combine)}"
    + `#versoCombine{--verso-combine:url("data:image/svg+xml,${encodeURIComponent("<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16' fill='none' stroke='black' stroke-width='1.3' stroke-linejoin='round'><path d='M2.5 1.5h5v6h-5zM8.5 8.5h5v6h-5zM10.5 2v3.5m-1.7-1.7h3.5M5 10v3.5m-1.7-1.7h3.5'/></svg>")}")}`
    // F26: the icon of "Password protection…", drawn like pdf.js's own.
    + "#versoPassword::before{-webkit-mask-image:var(--verso-password);mask-image:var(--verso-password)}"
    + `#versoPassword{--verso-password:url("data:image/svg+xml,${encodeURIComponent("<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16' fill='none' stroke='black' stroke-width='1.3' stroke-linejoin='round'><path d='M3.5 7.5h9v6h-9zM5.5 7.5v-2.5a2.5 2.5 0 0 1 5 0v2.5M8 9.8v1.6'/></svg>")}")}`
    // F27: the icon of "Recognise text (OCR)", drawn like pdf.js's own.
    + "#versoOcr::before{-webkit-mask-image:var(--verso-ocr);mask-image:var(--verso-ocr)}"
    + `#versoOcr{--verso-ocr:url("data:image/svg+xml,${encodeURIComponent("<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16' fill='none' stroke='black' stroke-width='1.3' stroke-linecap='round' stroke-linejoin='round'><path d='M2 5v-3h3M11 2h3v3M14 11v3h-3M5 14h-3v-3M5 5.5h6M8 5.5v5.5'/></svg>")}")}`
    + "@media (forced-colors:active){#versoDocBar,#versoDocBarThumb,#versoDocBarBubble{forced-color-adjust:none}"
    + "#versoDocBar{background-color:Canvas;border-inline-start:1px solid CanvasText}#versoDocBarThumb{background-color:CanvasText}"
    + "#versoDocBarThumb:hover,#versoDocBarThumb[data-dragging]{background-color:Highlight}}");
  const sheets = [sheet];
  // F18 (internal 16): the Graphite sheet built by the host, after pdf.js's own stylesheet in the cascade.
  if (typeof config.themeCss === "string" && config.themeCss.length > 0) {
    const theme = new CSSStyleSheet();
    theme.replaceSync(config.themeCss);
    sheets.push(theme);
  }
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, ...sheets];

  // Documents are opened by the host only. A file picker is refused unless it accepts images only (pdf.js "Add image":
  // the image stays in the renderer, no path reaches the host). pdf.js's open paths are refused by id as well.
  const openPathIds = new Set(["fileInput", "viewsManagerAddFilePicker"]);
  const imagesOnly = el => {
    const types = el.accept.split(",").map(t => t.trim()).filter(t => t.length > 0);
    return types.length > 0 && types.every(t => t.startsWith("image/"));
  };
  const isBlocked = el => el instanceof HTMLInputElement && el.type === "file" && (openPathIds.has(el.id) || !imagesOnly(el));
  window.addEventListener("click", e => {
    if (isBlocked(e.target)) {
      e.preventDefault();
      e.stopImmediatePropagation();
    }
  }, true);
  // Detached inputs never reach the window listener: guard the activation methods too (HTMLElement.prototype.click
  // itself, so click.call(detachedInput) is covered).
  const click = HTMLElement.prototype.click;
  HTMLElement.prototype.click = function () { if (!isBlocked(this)) click.call(this); };
  const showPicker = HTMLInputElement.prototype.showPicker;
  HTMLInputElement.prototype.showPicker = function () { if (!isBlocked(this)) showPicker.call(this); };
  // External links are anchors with target=_blank (externalLinkTarget = 2), the only way out the host offers to open;
  // pdf.js never needs window.open for them, and a script must not reach the confirmation box.
  window.open = () => null;

  // F11 tool defaults <-> AnnotationEditorParamsType (FREETEXT_SIZE, FREETEXT_COLOR, INK_COLOR, INK_THICKNESS, HIGHLIGHT_COLOR).
  const toolParams = { 11: "freeTextSize", 12: "freeTextColor", 21: "inkColor", 22: "inkThickness", 31: "highlightColor" };
  const clamp = (n, lo, hi) => Math.min(hi, Math.max(lo, Math.round(Number(n))));
  const toolValue = (name, value) =>
    name === "freeTextSize" ? clamp(value, 5, 100) : name === "inkThickness" ? clamp(value, 1, 20)
      : typeof value === "string" && /^#[0-9a-f]{6}$/i.test(value) ? value.toLowerCase() : null;

  document.addEventListener("webviewerloaded", () => {
    const options = window.PDFViewerApplicationOptions;
    options.set("disablePreferences", true); // first, so stored preferences cannot override the rest
    // F21 (internal 22): pdf.js opened its password dialog for this load: an open-password document.
    const passwordDialog = document.getElementById("passwordDialog");
    if (passwordDialog) {
      new MutationObserver(() => {
        if (passwordDialog.open) passwordAsked = true;
      }).observe(passwordDialog, { attributes: true, attributeFilter: ["open"] });
    }
    const official = {
      enableScripting: false,
      enableXfa: false,
      defaultUrl: "",
      localeProperties: { lang: config.lang },
      disableRange: true,
      disableStream: false,
      disableAutoFetch: false,
      annotationEditorMode: 0,
      enableSignatureEditor: false,
      enableUpdatedAddImage: false,
      enableAltText: false,
      enableComment: true, // F4: a text attached to a highlight, a drawing or an image
      enableHighlightFloatingButton: false,
      enableSplitMerge: true, // F21: pdf.js's page organiser; the host writes the result
      enableMerge: true,
      enableNewBadge: false,
      externalLinkTarget: 2,
      supportsDownloading: true,
      isOffscreenCanvasSupported: true,
      viewOnLoad: 1, // INITIAL: pdf.js's own per-origin view memory is not used; the host restores the last page (F11)
      viewerCssTheme: config.dark ? 2 : 0, // F18: DARK (color-scheme: dark, refined by the Graphite sheet); 0 = system, in high contrast
    };
    // F11 view preferences through the official options.
    if (Number.isInteger(prefs.scrollMode)) official.scrollModeOnLoad = prefs.scrollMode;
    if (Number.isInteger(prefs.spreadMode)) official.spreadModeOnLoad = prefs.spreadMode;
    if (Number.isInteger(prefs.sidebarView)) official.sidebarViewOnLoad = prefs.sidebarView;
    if (prefs.defaultZoom !== undefined) official.defaultZoomValue = String(prefs.defaultZoom);
    for (const [name, value] of Object.entries(official)) options.set(name, value);

    // F21 (internal 26): "Rotate pages right / left" in the "Manage" menu of the pages panel, before pdf.js builds that menu.
    const exportButton = document.getElementById("viewsManagerStatusActionExport");
    const rotateItems = [["versoRotateRight", config.rotateRightLabel, 1], ["versoRotateLeft", config.rotateLeftLabel, 3]].map(([id, label, turns]) => {
      const item = document.createElement("button");
      item.id = id;
      item.className = "noIcon";
      item.type = "button";
      item.tabIndex = -1;
      item.disabled = true;
      item.dataset.turns = String(turns);
      item.setAttribute("role", "menuitem");
      const text = document.createElement("span");
      text.textContent = label ?? "";
      item.append(text);
      exportButton?.before(item);
      return item;
    });
    if (exportButton) {
      new MutationObserver(() => {
        for (const item of rotateItems) item.disabled = exportButton.disabled;
      }).observe(exportButton, { attributes: true, attributeFilter: ["disabled"] });
    }

    const app = window.PDFViewerApplication;
    const lib = globalThis.pdfjsLib;
    // F24 (internal 25): "Edit text" after pdf.js's annotation tools, in #editorModeButtons. The host owns the mode: it answers with
    // textMode, after injecting textedit.js the first time.
    const editText = document.createElement("button");
    editText.id = "versoEditText";
    editText.className = "toolbarButton";
    editText.type = "button";
    editText.disabled = true;
    editText.title = config.editTextLabel ?? "";
    editText.setAttribute("aria-label", editText.title);
    editText.setAttribute("aria-pressed", "false");
    editText.addEventListener("click", () => post({ type: "textModeRequest" }));
    document.getElementById("editorModeButtons")?.append(editText);
    // F25 (internal 27): "Combine files…" in the "»" menu. The host shows its dialog; nothing of this page is sent.
    const combine = document.createElement("button");
    combine.id = "versoCombine";
    combine.className = "toolbarButton labeled";
    combine.type = "button";
    combine.title = config.combineLabel ?? "";
    combine.append(Object.assign(document.createElement("span"), { textContent: combine.title }));
    combine.addEventListener("click", () => {
      app.secondaryToolbar?.close();
      if (loaded) post({ type: "combineRequest" });
    });
    document.getElementById("documentProperties")?.before(combine);
    // F26 (internal 28): "Password protection…" in the "»" menu. The host shows its dialog; no password ever goes through the page.
    const password = document.createElement("button");
    password.id = "versoPassword";
    password.className = "toolbarButton labeled";
    password.type = "button";
    password.title = config.passwordLabel ?? "";
    password.append(Object.assign(document.createElement("span"), { textContent: password.title }));
    password.addEventListener("click", () => {
      app.secondaryToolbar?.close();
      if (loaded) post({ type: "passwordRequest" });
    });
    document.getElementById("documentProperties")?.before(password);
    // F4 (internal 29): saved comments are read with their author, date and replies, as pdf.js shows them without its comment manager.
    Object.defineProperty(lib.AnnotationLayer.prototype, "_commentManager", { get: () => null, set() {} });
    // F27 (internal 30): "Recognise text (OCR)" in the "»" menu. The host asks for the pages one by one (ocrPage).
    const ocrItem = document.createElement("button");
    ocrItem.id = "versoOcr";
    ocrItem.className = "toolbarButton labeled";
    ocrItem.type = "button";
    ocrItem.title = config.ocrLabel ?? "";
    ocrItem.append(Object.assign(document.createElement("span"), { textContent: ocrItem.title }));
    ocrItem.addEventListener("click", () => {
      app.secondaryToolbar?.close();
      if (loaded) post({ type: "ocrRequest" });
    });
    document.getElementById("documentProperties")?.before(ocrItem);
    // F28 (internal 31): "Redact" in the "»" menu. The host answers with redactMode, after injecting redact.js the first time.
    const redactItem = document.createElement("button");
    redactItem.id = "versoRedact";
    redactItem.className = "toolbarButton labeled";
    redactItem.type = "button";
    redactItem.title = config.redactLabel ?? "";
    redactItem.append(Object.assign(document.createElement("span"), { textContent: redactItem.title }));
    redactItem.addEventListener("click", () => {
      app.secondaryToolbar?.close();
      if (loaded) post({ type: "redactRequest" });
    });
    document.getElementById("documentProperties")?.before(redactItem);
    const failureReason = error =>
      error instanceof lib.InvalidPDFException ? "invalid" : error instanceof lib.PasswordException ? "password" : "unexpected";
    let loaded = false, initialized = false, pendingPage = 0, editorSelected = false, lastUserInput = -1e9, synthetic = false;
    let seq = 0, saving = false, requestId = 0, bytes = null, checkTimer = 0;
    let savedHash = "", reportedHash = "", savingHash = null;
    // Internal 17: the number of pages shown, copies and deletions included (pagesCount is the document's own count).
    const shownPages = () => app.pdfDocument?.pagesMapper?.pagesNumber ?? app.pagesCount;
    // pdf.js gives every page the size of the first until "pagesloaded": a page shown before then moves when a page before it has
    // another size (a turned page), so it is shown again then, unless the user moved the view in between (F21, internal 10). Only
    // what moves the view counts: a page command pressed meanwhile does not.
    let sizesKnown = false, shownEarly = null, lastViewMove = -1e9;
    const goTo = page => {
      if (page < 1 || page > shownPages()) return;
      app.page = page;
      if (!sizesKnown) shownEarly = { page, at: performance.now() };
    };

    // "modified": pdf.js signals only the first change after a save (onSetModified, internal 4), so every
    // change is detected by comparing the hash of the serialized annotations with the last saved one (internal 11).
    // A hash of what would be saved, independent of the view: the rect of an ink or highlight is padded according to the zoom
    // while its paths (the geometry) do not change, so that rect is left out; numbers are rounded to 0.01 pt.
    // serializable copies every stamp bitmap for a transfer that never happens here: released at once.
    const geometry = ["paths", "outlines", "quadPoints"];
    const stable = (key, value) => key === "bitmap" ? undefined : typeof value === "number" ? Math.round(value * 100) / 100 : value;
    // Annotations and form values only (F21 compares it with its saved value: savedAnnotationsHash); null when it cannot be computed.
    const annotationsHash = () => {
      try {
        const s = app.pdfDocument?.annotationStorage.serializable;
        for (const bitmap of s?.transfer ?? []) bitmap.close?.();
        if (!s?.map) return "";
        let h1 = 0xdeadbeef, h2 = 0x41c6ce57; // cyrb53
        for (const [key, value] of s.map) {
          let v = geometry.some(g => value[g] != null) ? { ...value, rect: undefined } : value;
          if (value.popup?.rect) v = { ...v, popup: { ...value.popup, rect: undefined } }; // placed beside the annotation: same padding
          const text = key + ":" + JSON.stringify(v, stable) + "\n";
          for (let i = 0; i < text.length; i++) {
            const c = text.charCodeAt(i);
            h1 = Math.imul(h1 ^ c, 2654435761);
            h2 = Math.imul(h2 ^ c, 1597334677);
          }
        }
        h1 = Math.imul(h1 ^ (h1 >>> 16), 2246822507) ^ Math.imul(h2 ^ (h2 >>> 13), 3266489909);
        h2 = Math.imul(h2 ^ (h2 >>> 16), 2246822507) ^ Math.imul(h1 ^ (h1 >>> 13), 3266489909);
        return (h2 >>> 0).toString(16) + (h1 >>> 0).toString(16) + ":" + s.map.size;
      } catch {
        return null;
      }
    };

    // F21 (internal 17): the order shown, as source page numbers; null when unchanged. Undoing the only deletion gives pdf.js's
    // identity array back, which counts as unchanged. No mapper (pdf.js changed): no page changes are possible through it.
    const mapping = () => {
      const doc = app.pdfDocument;
      const m = doc?.pagesMapper?.getMapping?.();
      if (!doc || !m) return null;
      if (m.length === doc.numPages && m.every((id, i) => id === i + 1)) return null;
      return Array.from(m);
    };
    // The "modified" hash: annotations, form values and the page order (a change of pages is a change of the document).
    const currentHash = () => {
      const annotations = annotationsHash();
      if (annotations === null) return null;
      const m = mapping();
      return annotations + "|p:" + (m ? m.join(",") : "");
    };

    // F21 page tools: full (no markup annotation, nothing unsaved), select (annotated, nothing unsaved:
    // select and export only), none (checking, or anything unsaved). Markup annotations saved in the file are found once per load
    // with the public API (getPage, getAnnotations); unsaved ones are editors in annotationStorage (internal 20).
    const markupSubtypes = new Set(Array.isArray(config.markupSubtypes) ? config.markupSubtypes : []);
    let scanDone = false;
    let scanAnnotated = false;
    let savedAnnotationsHash = "";
    let savingAnnotationsHash = null;
    let toolsLevel = "";
    let toolsReason = "";
    let lastPagesState = null;
    let pagesLocked = false; // pagesPolicy: a signed document, page changes not accepted yet by the user
    let workingCopy = false; // pagesPolicy: the page shows an inserted PDF not saved yet (a page change too)
    // F21: nothing is allowed before the host's first pagesPolicy of this load; busy from a pageOrderRequest until the
    // next load or pagesPolicy {busy: false}; password: pdf.js asked for an open password (qpdf cannot rewrite such a file).
    let policyReceived = false;
    let busy = false;
    let passwordAsked = false;
    let orderRequest = 0;
    let orderBytes = null;
    let exportPositions = [];
    let rotatePositions = [];
    let ocrPicture = null;
    let editorMode = 0;
    let lastAnnotateBlocked = -1e9;
    const hasEditor = () => {
      try {
        for (const [, value] of app.pdfDocument?.annotationStorage ?? []) {
          if (typeof value?.serialize === "function") return true;
        }
        return false;
      } catch {
        return true;
      }
    };
    const availability = annotations => {
      if (passwordAsked) return ["none", "password"];
      if (!scanDone) return ["none", "checking"];
      if (annotations === null || annotations !== savedAnnotationsHash || typing()) return ["none", "unsaved"];
      if (scanAnnotated || hasEditor()) return ["select", "annotated"];
      return ["full", "none"];
    };
    const updatePagesTools = (annotations = annotationsHash()) => {
      const [level, reason] = availability(annotations);
      document.documentElement.dataset.versoPages = level;
      if (loaded && (level !== toolsLevel || reason !== toolsReason)) {
        toolsLevel = level;
        toolsReason = reason;
        post({ type: "pagesTools", level, reason });
      }
      return [level, reason];
    };
    const setAnnotateLocked = locked => {
      annotateLocked = locked;
      document.documentElement.dataset.versoAnnotate = locked ? "locked" : "available";
    };
    // Annotation tools are unavailable while page changes are not saved (a changed order, or an insertion not saved: the host's
    // working copy), during a page operation of the host, and before its first pagesPolicy. When they become unavailable, an
    // active tool is turned off (internal 5).
    const setBusy = value => {
      busy = value;
      document.documentElement.dataset.versoBusy = String(value);
      updateAnnotateLock();
    };
    // Only page changes turn the active tool off: a running operation or the wait for the policy leave the editors as they are.
    let pagesLockedTools = false;
    const updateAnnotateLock = () => {
      const pagesChanged = workingCopy || (lastPagesState?.altered ?? false);
      const wasPagesLocked = pagesLockedTools;
      pagesLockedTools = pagesChanged;
      setAnnotateLocked(!policyReceived || busy || pagesChanged);
      if (pagesChanged && !wasPagesLocked && editorMode !== 0) app.eventBus.dispatch("switchannotationeditormode", { source: null, mode: 0 });
    };

    const check = () => {
      clearTimeout(checkTimer);
      checkTimer = 0;
      if (!loaded || saving) return; // the save path checks again once its bytes exist
      const annotations = annotationsHash();
      updatePagesTools(annotations);
      const m = mapping();
      // No hash: assume modified rather than lose a change.
      const hash = annotations === null ? "unknown" : annotations + "|p:" + (m ? m.join(",") : "");
      // savingHash: what the bytes being saved contain (changes committed just before the save are in them, not unsaved).
      if (hash === savedHash || hash === reportedHash || hash === savingHash) return;
      reportedHash = hash;
      post({ type: "modified", seq: ++seq });
    };

    // pagesState {altered, count} after each change of either; annotation tools follow (updateAnnotateLock).
    const updatePagesState = () => {
      if (!loaded) return;
      const altered = mapping() !== null;
      const count = shownPages();
      if (lastPagesState && lastPagesState.altered === altered && lastPagesState.count === count) return;
      lastPagesState = { altered, count };
      post({ type: "pagesState", altered, count });
      updateAnnotateLock();
    };

    // Markup annotations saved in the file, page by page, stopping at the first one; a pdf.js error counts as annotated.
    async function scanAnnotations(doc) {
      let annotated = false;
      try {
        for (let i = 1; i <= doc.numPages && !annotated; i++) {
          const page = await doc.getPage(i);
          const annotations = await page.getAnnotations({ intent: "any" });
          annotated = annotations.some(a => markupSubtypes.has(a.subtype));
        }
      } catch {
        annotated = true;
      }
      if (app.pdfDocument !== doc) return;
      scanAnnotated = annotated;
      scanDone = true;
      updatePagesTools();
    }
    const scheduleCheck = () => { if (!checkTimer) checkTimer = setTimeout(check, 250); };
    // Before a save only: free texts being typed are committed with pdf.js's own Ctrl+Enter, sent to each editor in edit mode
    // without bubbling, so no viewer shortcut sees it (internal 14); a comment being typed, with its Save button (internal 29).
    const commitEditing = () => {
      synthetic = true;
      try {
        for (const el of document.querySelectorAll('.freeTextEditor [contenteditable="true"]'))
          el.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", ctrlKey: true, bubbles: false, cancelable: true }));
        commentSave()?.click();
      } finally {
        synthetic = false;
      }
    };
    for (const type of ["pointerup", "keyup", "input", "change", "paste", "drop", "dragend"]) document.addEventListener(type, scheduleCheck, true);
    // Text typed in a free text or a comment not yet committed is not in the hash: the typing itself marks the tab modified (once).
    document.addEventListener("input", e => {
      if (!loaded || reportedHash === "typing" || !(e.target instanceof Element)) return;
      if (e.target.id === "commentManagerTextInput" ? !e.target.value : !e.target.closest(".freeTextEditor") || !e.target.textContent) return;
      reportedHash = "typing";
      post({ type: "modified", seq: ++seq });
    }, true);
    // F11: only what the user chooses becomes a default, not what a document asks for (/PageMode, /PageLayout).
    // versocommand: a command of the window's ribbon (F29).
    for (const type of ["pointerdown", "keydown", "click", "change", "input", "wheel", "versocommand"])
      document.addEventListener(type, () => {
        if (!synthetic) lastUserInput = performance.now();
      }, true);
    // What moves the view (internal 10): the wheel and pointer outside the pages panel's boxes and menu, a thumbnail, the navigation
    // keys outside a text field, the ribbon's page commands (versocommand detail).
    const viewKeys = new Set(["PageUp", "PageDown", "Home", "End", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", " "]);
    const viewCommands = new Set(["page", "firstPage", "previousPage", "nextPage", "lastPage"]);
    const movesView = e => {
      const target = e.target instanceof Element ? e.target : null;
      if (e.type === "versocommand") return viewCommands.has(e.detail);
      if (e.type === "keydown") return viewKeys.has(e.key) && !target?.closest("input, textarea, select, [contenteditable], #viewsManager");
      return !target?.closest("#viewsManagerStatus, #viewsManager input[type=checkbox]");
    };
    for (const type of ["pointerdown", "wheel", "keydown", "versocommand"])
      document.addEventListener(type, e => {
        if (!synthetic && movesView(e)) lastViewMove = performance.now();
      }, true);
    const byUser = () => initialized && performance.now() - lastUserInput < 2000;

    // F17 (internal 15): in "page" scroll mode, the wheel at the bottom (top) of the page turns to the next
    // (previous) page, one page per notch, so a fast spin goes through several pages, up to the end of the document. A notch is
    // one event in line or page delta mode, and 100 px of deltaY in pixel mode (what a trackpad and Chromium's wheel send), summed
    // while at the edge. A page taller than the view scrolls first (16 px edge tolerance: pdf.js's page border and spacing).
    // Ctrl+wheel stays pdf.js's zoom; presentation mode turns pages itself.
    const PageScrollMode = 3;
    const EdgeSlackPx = 16;
    const PixelsPerNotch = 100;
    const IdleResetMs = 1000;
    let pendingPixels = 0; // pixels summed at the edge, in the current direction
    let lastWheel = -1e9;
    let docBar = null; // F23 (below): {bar, thumb, bubble, resize}, created when "page" mode is first shown
    const atEdge = (c, direction) => direction > 0 ? c.scrollHeight - c.clientHeight - c.scrollTop <= EdgeSlackPx : c.scrollTop <= EdgeSlackPx;
    const turn = (viewer, container, direction) => {
      if (direction > 0) viewer.nextPage();
      else if (viewer.previousPage()) requestAnimationFrame(() => { container.scrollTop = container.scrollHeight; });
    };
    window.addEventListener("wheel", e => {
      const viewer = app.pdfViewer;
      if (!viewer || viewer.scrollMode !== PageScrollMode || viewer.isInPresentationMode || viewer.isChangingPresentationMode) return;
      if (e.ctrlKey || e.metaKey || e.deltaY === 0 || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return;
      const container = viewer.container;
      if (!(e.target instanceof Node)) return;
      // F23: over the document scrollbar, the wheel does what it does over the page.
      const onBar = docBar !== null && docBar.bar.contains(e.target);
      if (!onBar && !container.contains(e.target)) return;
      const direction = Math.sign(e.deltaY);
      if (Math.sign(pendingPixels) !== direction || e.timeStamp - lastWheel > IdleResetMs) pendingPixels = 0;
      lastWheel = e.timeStamp;
      // A form field or free text that can still scroll this way keeps the wheel.
      const field = e.target instanceof Element ? e.target.closest("textarea, select, [contenteditable]") : null;
      const fieldScrolls = field && (direction > 0 ? field.scrollTop + field.clientHeight < field.scrollHeight - 1 : field.scrollTop > 0);
      if (fieldScrolls || !atEdge(container, direction)) {
        pendingPixels = 0; // ordinary scrolling inside the page (or the field)
        if (onBar) {
          e.preventDefault(); // the bar is not the scroller: it scrolls the page itself
          container.scrollBy(0, wheelPixels(e, container));
        }
        return;
      }
      e.preventDefault(); // at the edge the wheel turns pages, it never scrolls the new page
      if (e.deltaMode !== WheelEvent.DOM_DELTA_PIXEL) {
        turn(viewer, container, direction);
        return;
      }
      pendingPixels += e.deltaY;
      while (Math.abs(pendingPixels) >= PixelsPerNotch) {
        pendingPixels -= direction * PixelsPerNotch;
        turn(viewer, container, direction);
      }
    }, { capture: true, passive: false });
    // Chromium's line height for the wheel; a page is the view.
    const wheelPixels = (e, container) => e.deltaMode === WheelEvent.DOM_DELTA_LINE ? e.deltaY * 40
      : e.deltaMode === WheelEvent.DOM_DELTA_PAGE ? e.deltaY * container.clientHeight : e.deltaY;

    // ---- F23 (internal 23): the document scrollbar of "page" scroll mode ----
    // pdf.js holds only the page (or spread) shown in its container there, so the container's scrollbar spans that page alone.
    // This bar spans the document: one unit per page; the view starts at the first page shown plus the part of it scrolled.
    // It covers the container's scrollbar gutter, kept in this mode. Everything is computed once per animation frame from the
    // container and the pages shown (one or two elements), never from the page count; nothing runs in the other modes.
    const DocBarMinThumbPx = 28;
    const DocBarMinWidthPx = 12;
    const DocBarRepeatDelayMs = 400;
    const DocBarRepeatEveryMs = 80;
    let docBarOn = false;
    let docBarFrame = 0;
    let docBarLayout = null; // last frame: {n, first, count, fits, len, range, track, size}
    let docBarDrag = null; // {id, grab, y, target, pos, labels}
    let docBarRepeat = null; // {id, direction, y, timer}
    let labelsDoc = null;
    let docLabels = null;

    const scheduleDocBar = () => {
      if (!docBarFrame) docBarFrame = requestAnimationFrame(renderDocBar);
    };
    const pageModeShown = mode =>
      mode === PageScrollMode && !!app.pdfDocument && !app.pdfViewer.isInPresentationMode && shownPages() > 0;

    // The pages pdf.js shows in "page" mode: the current one, or the two of a spread (#viewer > .page, #viewer > .spread > .page).
    // Children only: a page's text layer can hold thousands of elements. #viewer is not the container's first child (pdf.js puts
    // #hiddenCopyElement before it).
    const shownRange = container => {
      let first = 0;
      let last = 0;
      const viewerElement = document.getElementById("viewer");
      for (const child of viewerElement && container.contains(viewerElement) ? viewerElement.children : []) {
        for (const div of child.classList.contains("spread") ? child.children : [child]) {
          const number = Number(div.dataset.pageNumber);
          if (!div.classList.contains("page") || !Number.isInteger(number)) continue;
          if (!first || number < first) first = number;
          if (number > last) last = number;
        }
      }
      return first ? [first, last - first + 1] : [Math.max(app.page, 1), 1];
    };
    // The scrollTop that puts the view at document position pos (in pages) within the pages shown.
    const scrollTopFor = (pos, first, count, container) =>
      Math.min(Math.max((pos - (first - 1)) / count * container.scrollHeight, 0), container.scrollHeight - container.clientHeight);

    function createDocBar() {
      const bar = document.createElement("div");
      bar.id = "versoDocBar";
      bar.hidden = true;
      bar.setAttribute("role", "scrollbar");
      bar.setAttribute("aria-orientation", "vertical");
      bar.setAttribute("aria-controls", "viewerContainer");
      bar.setAttribute("aria-valuemin", "1");
      const thumb = document.createElement("div");
      thumb.id = "versoDocBarThumb";
      bar.append(thumb);
      const bubble = document.createElement("div");
      bubble.id = "versoDocBarBubble";
      bubble.hidden = true;
      bubble.setAttribute("aria-hidden", "true");
      const container = app.pdfViewer.container;
      (document.getElementById("mainContainer") ?? container.parentElement).append(bar, bubble);
      docBar = { bar, thumb, bubble, resize: new ResizeObserver(scheduleDocBar) };
      bar.addEventListener("pointerdown", docBarPointerDown);
      bar.addEventListener("pointermove", docBarPointerMove);
      for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) bar.addEventListener(type, docBarPointerEnd);
      bar.addEventListener("mousedown", e => e.preventDefault()); // the focus stays where it is, nothing is selected
    }

    // Synchronous on a mode change: the gutter must be in place before pdf.js computes a fitting zoom for the new mode.
    function setDocBarOn(on) {
      if (on === docBarOn) return;
      docBarOn = on;
      const root = document.documentElement;
      if (on) root.dataset.versoDocbar = "on";
      else delete root.dataset.versoDocbar;
      if (on && !docBar) createDocBar();
      if (!docBar) return;
      docBar.bar.hidden = !on;
      if (on) {
        const container = app.pdfViewer.container;
        docBar.resize.observe(container); // window, side panel
        docBar.resize.observe(document.getElementById("viewer") ?? container); // zoom, rotation, page size
      } else {
        docBar.resize.disconnect();
        stopDocBarRepeat();
        endDocBarDrag(false);
      }
    }

    function renderDocBar() {
      docBarFrame = 0;
      const viewer = app.pdfViewer;
      setDocBarOn(!!viewer && pageModeShown(viewer.scrollMode));
      if (!docBarOn) return;
      const container = viewer.container;
      const n = shownPages();
      const [first, count] = shownRange(container);
      const height = container.scrollHeight;
      // pdf.js leaves a few pixels around a fitting page (F17's edge tolerance): such a page counts as fitting.
      const fits = height - container.clientHeight <= EdgeSlackPx;
      const len = fits ? count : count * container.clientHeight / height;
      const range = Math.max(n - len, 0);
      const top = Math.min(Math.max(first - 1 + (fits ? 0 : count * container.scrollTop / height), 0), range);
      const { bar, thumb } = docBar;
      const width = Math.max(container.offsetWidth - container.clientWidth, DocBarMinWidthPx) + "px";
      if (bar.style.width !== width) bar.style.width = width;
      const track = bar.clientHeight;
      const size = Math.min(track, Math.max(DocBarMinThumbPx, track * len / n));
      docBarLayout = { n, first, count, fits, len, range, track, size };
      thumb.style.height = size + "px";
      bar.setAttribute("aria-valuemax", String(n));
      if (docBarDrag) {
        dragDocBar();
        return;
      }
      placeThumb(range > 0 ? (track - size) * top / range : 0);
      bar.setAttribute("aria-valuenow", String(Math.min(Math.max(app.page, 1), n)));
    }
    const placeThumb = y => {
      docBar.thumb.style.transform = `translateY(${y}px)`;
    };

    // Dragging: the thumb follows the pointer and the bubble names the page aimed at; that page is shown on release only
    // (hundreds of pages are never drawn on the way). Within the pages shown, a page taller than the view scrolls live.
    function dragDocBar() {
      const { n, first, count, fits, len, range, track, size } = docBarLayout;
      const drag = docBarDrag;
      const free = track - size;
      const y = Math.min(Math.max(drag.y - docBar.bar.getBoundingClientRect().top - drag.grab, 0), free);
      placeThumb(y);
      const pos = free > 0 ? range * y / free : 0;
      const target = Math.min(Math.max(Math.floor(pos + len / 2) + 1, 1), n); // the page under the middle of the view
      drag.pos = pos;
      drag.target = target;
      if (!fits && target >= first && target < first + count) {
        const container = app.pdfViewer.container;
        const scrollTop = scrollTopFor(pos, first, count, container);
        if (Math.abs(container.scrollTop - scrollTop) >= 1) container.scrollTop = scrollTop;
      }
      docBar.bar.setAttribute("aria-valuenow", String(target));
      const label = drag.labels && docLabels?.length === n ? docLabels[target - 1] : null;
      const { bar, bubble } = docBar;
      bubble.textContent = label ? `${label} (${target} / ${n})` : `${target} / ${n}`;
      bubble.style.top = bar.offsetTop + y + size / 2 + "px";
      bubble.style.insetInlineEnd = bar.offsetWidth + 8 + "px";
      bubble.hidden = false;
    }

    function endDocBarDrag(navigate) {
      const drag = docBarDrag;
      if (!drag) return;
      docBarDrag = null;
      delete docBar.thumb.dataset.dragging;
      docBar.bubble.hidden = true;
      const layout = docBarLayout;
      if (navigate && layout && (drag.target < layout.first || drag.target >= layout.first + layout.count)) {
        goTo(drag.target);
        // pdf.js shows the page at its top; a page taller than the view is then placed where the thumb was dropped.
        requestAnimationFrame(() => {
          const container = app.pdfViewer.container;
          if (container.scrollHeight - container.clientHeight <= EdgeSlackPx) return;
          const [first, count] = shownRange(container);
          container.scrollTop = scrollTopFor(drag.pos, first, count, container);
        });
      }
      scheduleDocBar();
    }

    // pdf.js's own rule (_initializePageLabels): labels are shown unless they are all "1", "2"… or all empty. Read once per
    // document, at the first drag (public getPageLabels()).
    function loadLabels() {
      const doc = app.pdfDocument;
      if (!doc || labelsDoc === doc) return;
      labelsDoc = doc;
      docLabels = null;
      doc.getPageLabels().then(labels => {
        if (labelsDoc !== doc || !Array.isArray(labels) || options.get("disablePageLabels")) return;
        let standard = 0;
        let empty = 0;
        for (let i = 0; i < labels.length; i++) {
          if (labels[i] === String(i + 1)) standard++;
          else if (labels[i] === "") empty++;
          else break;
        }
        if (standard >= labels.length || empty >= labels.length) return;
        docLabels = labels;
        if (docBarDrag) scheduleDocBar();
      }, () => {});
    }

    // A click on the track turns one page towards the pointer; held, it repeats until the thumb reaches the pointer.
    function stepDocBar() {
      const viewer = app.pdfViewer;
      if (docBarRepeat.direction > 0) viewer.nextPage();
      else viewer.previousPage();
    }
    function repeatDocBar() {
      const repeat = docBarRepeat;
      if (!repeat) return;
      const box = docBar.thumb.getBoundingClientRect();
      if (repeat.direction > 0 ? repeat.y > box.bottom : repeat.y < box.top) stepDocBar();
      repeat.timer = setTimeout(repeatDocBar, DocBarRepeatEveryMs);
    }
    function stopDocBarRepeat() {
      if (!docBarRepeat) return;
      clearTimeout(docBarRepeat.timer);
      docBarRepeat = null;
    }

    function docBarPointerDown(e) {
      if (e.button !== 0 || !docBarLayout || docBarDrag || docBarRepeat) return;
      const { bar, thumb } = docBar;
      const box = thumb.getBoundingClientRect();
      bar.setPointerCapture(e.pointerId);
      if (e.target === thumb) {
        // Page labels follow the document's pages while their order is unchanged (F21).
        docBarDrag = { id: e.pointerId, grab: e.clientY - box.top, y: e.clientY, target: 0, pos: 0, labels: mapping() === null };
        thumb.dataset.dragging = "true";
        loadLabels();
        scheduleDocBar();
        return;
      }
      docBarRepeat = { id: e.pointerId, direction: e.clientY < box.top ? -1 : 1, y: e.clientY, timer: 0 };
      stepDocBar();
      docBarRepeat.timer = setTimeout(repeatDocBar, DocBarRepeatDelayMs);
    }
    function docBarPointerMove(e) {
      if (docBarDrag?.id === e.pointerId) {
        docBarDrag.y = e.clientY;
        scheduleDocBar();
      } else if (docBarRepeat?.id === e.pointerId) docBarRepeat.y = e.clientY;
    }
    function docBarPointerEnd(e) {
      if (docBarDrag?.id === e.pointerId) {
        const release = e.type === "pointerup";
        if (release && docBarLayout) {
          docBarDrag.y = e.clientY; // the target of the release itself, not of the last frame
          dragDocBar();
        }
        endDocBarDrag(release);
      }
      if (docBarRepeat?.id === e.pointerId) stopDocBarRepeat();
    }

    // F3: Ctrl+Home and Ctrl+End, the first and last page shown, whatever the scroll mode and wherever the focus is. Chromium only scrolls the
    // element that has the focus, and pdf.js has no such shortcut. Left alone in a field, a text being typed and a dialog.
    // The jump runs in a timer, after the one in which pdf.js shows a page of its own choice once pages changed, and update() records the
    // new place at once: pdf.js records it a frame late, and a resize before then zooms back to the old one (internal 15).
    window.addEventListener("keydown", e => {
      if (!e.ctrlKey || e.shiftKey || e.altKey || e.metaKey || e.key !== "Home" && e.key !== "End") return;
      if (!loaded || !(e.target instanceof Element) || e.target.isContentEditable || e.target.closest("input:not([type=checkbox]), textarea, select, dialog")) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      const first = e.key === "Home";
      setTimeout(() => {
        goTo(first ? 1 : shownPages());
        app.pdfViewer.update();
      });
      app.pdfViewer.focus();
    }, true);

    // ---- F21 guards (internals 19 and 21): window capture listeners, before pdf.js's own ----
    const stop = e => {
      e.preventDefault();
      e.stopImmediatePropagation();
    };
    // F21: refused for changes not saved after a click (the ribbon's commands included), the host also offers to save them first
    // (saveFirst); never for a drag or a key.
    let clicked = false;
    const blocked = reason => {
      post({ type: "pagesBlocked", reason });
      if (clicked && reason === "unsaved") post({ type: "saveFirst", action: "pages" });
    };
    // A gesture that changes pages: level full only, after the signature warning; otherwise refused with its reason (one message).
    const changeAllowed = () => {
      if (!loaded || !policyReceived || busy) return false; // silently: the host's operation or policy comes first
      const [level, reason] = updatePagesTools();
      if (level !== "full") {
        blocked(reason);
        return false;
      }
      if (pagesLocked) {
        post({ type: "pagesGuard", reason: "signed" });
        return false;
      }
      return true;
    };
    // Selecting pages (checkboxes, the "Manage" menu): levels full and select.
    const selectAllowed = () => {
      if (!loaded || !policyReceived || busy) return false;
      const [level, reason] = updatePagesTools();
      if (level !== "none") return true;
      blocked(reason);
      return false;
    };
    // The "Manage" menu opened with no page ticked acts on the page shown, as the ribbon's page commands do (F21, internal 26): that page
    // is ticked before pdf.js opens the menu, and unticked once the menu has closed, after the item chosen has taken the selection.
    const manageButton = document.getElementById("viewsManagerStatusActionButton");
    const manageOpen = () => manageButton?.getAttribute("aria-expanded") === "true";
    let shownTicked = null;
    const tickShownPage = () => {
      if (shownTicked || manageOpen() || checkedPositions().length > 0) return;
      const box = document.querySelector(`#thumbnailsView .thumbnail[page-number="${app.page}"] > input[type=checkbox]`);
      box?.click(); // through the guards of a tick (the click listener below)
      if (box?.checked) shownTicked = box;
    };
    if (manageButton) {
      new MutationObserver(() => {
        const box = shownTicked;
        if (!box || manageOpen()) return;
        shownTicked = null;
        setTimeout(() => {
          if (box.isConnected && box.checked) box.click();
        }, 0);
      }).observe(manageButton, { attributes: true, attributeFilter: ["aria-expanded"] });
    }
    window.addEventListener("keydown", e => {
      if (e.target !== manageButton || ![" ", "Enter", "ArrowDown", "ArrowUp", "Home", "End"].includes(e.key)) return;
      if (!manageOpen() && checkedPositions().length === 0 && selectAllowed()) tickShownPage();
    }, true);
    // Keys of the "Manage" menu: every item that can be used, ours included (internal 26).
    window.addEventListener("keydown", e => {
      const menu = e.target instanceof Element ? e.target.closest("#viewsManagerStatusActionOptions") : null;
      const step = { ArrowDown: 1, ArrowUp: -1, Home: 0, End: 0 }[e.key];
      if (!menu || step === undefined) return;
      const items = [...menu.querySelectorAll("button:not(:disabled)")];
      if (items.length === 0) return;
      stop(e);
      const at = items.indexOf(e.target.closest("button"));
      items.at(e.key === "Home" ? 0 : e.key === "End" ? -1 : (at + step) % items.length).focus();
    }, true);
    const checkedPositions = () => [...document.querySelectorAll("#thumbnailsView .thumbnail > input[type=checkbox]:checked")]
      .map(box => parseInt(box.parentElement?.getAttribute("page-number") ?? "", 10))
      .filter(Number.isInteger);
    // A refused item of pdf.js's "Manage" menu: stopped on the item itself, at the target phase (before pdf.js's own listener on it),
    // so that the menu's capture listener still closes the menu, as after any click on an item.
    const stopAtItem = (e, item) => {
      e.preventDefault();
      item.addEventListener("click", ev => ev.stopImmediatePropagation(), { capture: true, once: true });
    };
    window.addEventListener("click", e => {
      clicked = true;
      try {
        pagesClick(e);
      } finally {
        clicked = false;
      }
    }, true);
    function pagesClick(e) {
      if (!(e.target instanceof Element)) return;
      const target = e.target;
      // "+": always the host's dialog (never pdf.js's file picker), inserted after the current page.
      if (target.closest("#viewsManagerAddFileButton")) {
        stop(e);
        if (changeAllowed()) post({ type: "insertRequest", after: Math.min(Math.max(app.page, 1), shownPages()) });
        return;
      }
      // "Export selected…": always the host's dialog and qpdf (never pdf.js's rebuild and download); the selection stays here.
      const exportItem = target.closest("#viewsManagerStatusActionExport");
      if (exportItem) {
        stopAtItem(e, exportItem);
        if (!selectAllowed()) return;
        const positions = checkedPositions();
        if (positions.length === 0) return;
        exportPositions = positions;
        post({ type: "exportRequest", count: positions.length });
        return;
      }
      // "Rotate pages": written by the host with qpdf. The pages keep their order, so a document with saved annotations allows it too
      // (level select); a signed one asks first.
      const rotateItem = rotateItems.find(item => item.contains(target));
      if (rotateItem) {
        if (!selectAllowed()) return;
        const positions = checkedPositions();
        if (positions.length === 0) return;
        if (pagesLocked) {
          post({ type: "pagesGuard", reason: "signed" });
          return;
        }
        rotatePositions = positions;
        post({ type: "rotateRequest", count: positions.length, turns: Number(rotateItem.dataset.turns) });
        return;
      }
      const menuItem = target.closest("#viewsManagerStatusActionCopy, #viewsManagerStatusActionCut, #viewsManagerStatusActionDelete");
      if (menuItem) {
        if (!changeAllowed()) stopAtItem(e, menuItem);
        return;
      }
      if (target.closest(".thumbnailPasteButton")) {
        if (!changeAllowed()) stop(e);
        return;
      }
      // At level none the checkbox stays unchecked and the menu does not open.
      if (target.closest("#viewsManagerStatusActionButton") || target.matches(".thumbnail > input[type=checkbox]")) {
        if (!selectAllowed()) stop(e);
        else if (target.closest("#viewsManagerStatusActionButton")) tickShownPage();
      }
    }
    // Delete, Backspace, Ctrl+X, Ctrl+C on selected thumbnails (pdf.js does nothing without a selection: no message then).
    window.addEventListener("keydown", e => {
      if (!(e.target instanceof Element) || !e.target.closest("#thumbnailsView")) return;
      const remove = e.key === "Delete" || e.key === "Backspace";
      const clipboard = (e.ctrlKey || e.metaKey) && (e.key === "x" || e.key === "X" || e.key === "c" || e.key === "C");
      if (!remove && !clipboard) return;
      if (checkedPositions().length === 0) return;
      if (!changeAllowed()) stop(e);
    }, true);
    // Dragging a thumbnail: pdf.js starts beyond 5 px of pointermove; a refused drag never reaches it. A click (go to the page)
    // is never held back.
    let drag = null;
    window.addEventListener("pointerdown", e => {
      drag = null;
      if (e.button !== 0 || !(e.target instanceof Element) || !e.target.classList.contains("thumbnailImageContainer")) return;
      drag = { id: e.pointerId, x: e.clientX, y: e.clientY, blocked: false };
    }, true);
    window.addEventListener("pointermove", e => {
      if (!drag || e.pointerId !== drag.id) return;
      if (drag.blocked) {
        e.stopImmediatePropagation();
        return;
      }
      if (Math.abs(e.clientX - drag.x) <= 5 && Math.abs(e.clientY - drag.y) <= 5) return;
      if (changeAllowed()) {
        drag = null;
        return;
      }
      drag.blocked = true;
      e.stopImmediatePropagation();
    }, true);
    for (const type of ["pointerup", "pointercancel"]) {
      window.addEventListener(type, e => {
        if (drag?.id === e.pointerId) drag = null;
      }, true);
    }

    // Annotation tools and form filling while page changes are not saved: refused, the host shows its banner again.
    // ask: a click on a tool (the ribbon's included): the host also offers to save the page changes first (saveFirst, F21).
    const annotateBlocked = (e, ask = false) => {
      stop(e);
      if (!policyReceived || busy) return; // no banner for a lock of a few milliseconds or a running operation
      const now = performance.now();
      if (now - lastAnnotateBlocked < 500) return; // one message per gesture (several events make one click)
      lastAnnotateBlocked = now;
      post({ type: "annotateBlocked" });
      if (ask) post({ type: "saveFirst", action: "annotate" });
    };
    const formField = ".annotationLayer :is(input, textarea, select)";
    // During a page operation of the host, pdf.js's Undo bar (the deletion it would undo is being written) and the editors (no new
    // annotation, no move) wait too: refused silently.
    window.addEventListener("click", e => {
      if (busy && e.target instanceof Element && e.target.closest("#viewsManagerStatusUndo")) stop(e);
    }, true);
    for (const type of ["pointerdown", "mousedown", "click", "dblclick", "keydown"]) {
      window.addEventListener(type, e => {
        if (busy && e.target instanceof Element && e.target.closest(".annotationEditorLayer")) stop(e);
      }, true);
    }
    window.addEventListener("click", e => {
      if (annotateLocked && e.target instanceof Element && e.target.closest(toolButtons)) annotateBlocked(e, true);
    }, true);
    for (const type of ["pointerdown", "mousedown", "click", "keydown", "focusin"]) {
      window.addEventListener(type, e => {
        if (!annotateLocked || !(e.target instanceof Element) || !e.target.matches(formField)) return;
        annotateBlocked(e);
        e.target.blur();
      }, true);
    }
    // A paste reaches pdf.js's editors from the document, whatever has the focus: only the viewer's own text fields (find, page
    // number) keep it.
    window.addEventListener("paste", e => {
      const textField = e.target instanceof Element && e.target.matches("input, textarea") && !e.target.matches(formField);
      if (annotateLocked && !textField) annotateBlocked(e);
    }, true);

    app.initializedPromise.then(() => {
      post({ type: "ready", pdfjsVersion: lib.version });
      const bus = app.eventBus;
      bus.on("documentloaded", () => {
        const doc = app.pdfDocument;
        loaded = true;
        editText.disabled = false;
        savedHash = reportedHash = currentHash() ?? "";
        savedAnnotationsHash = annotationsHash() ?? "";
        post({ type: "loaded", numPages: doc.numPages, fingerprint: doc.fingerprints[0] });
        // F21: the page tools are unavailable ("checking") until the saved annotations are known.
        lastPagesState = { altered: false, count: doc.numPages };
        updateAnnotateLock(); // locked until the host's pagesPolicy, which follows this message
        updatePagesTools();
        // F21: the scan waits for the first page drawn (at most 2 s), so that it never delays the display.
        let scanStarted = false;
        const startScan = () => {
          if (scanStarted) return;
          scanStarted = true;
          scanAnnotations(doc);
        };
        bus.on("pagerendered", startScan, { once: true });
        setTimeout(startScan, 2000);
        const storage = doc.annotationStorage;
        const previous = storage.onSetModified;
        storage.onSetModified = () => {
          previous?.();
          check();
        }; // chained after the viewer's own callback
      });
      bus.on("documentinit", () => {
        initialized = true;
        if (pendingPage) goTo(pendingPage);
      });
      bus.on("pagesloaded", () => {
        sizesKnown = true;
        if (shownEarly && lastViewMove < shownEarly.at) app.pdfViewer.scrollPageIntoView({ pageNumber: shownEarly.page });
        shownEarly = null;
      });
      bus.on("documenterror", () => {
        const task = app.pdfLoadingTask;
        const reason = task ? task.promise.then(() => "unexpected", failureReason) : Promise.resolve("unexpected");
        reason.then(r => post({ type: "loadFailed", reason: r }));
      });
      bus.on("editingstateschanged", e => {
        editorSelected = !!e.details?.hasSelectedEditor;
        scheduleCheck();
      });
      bus.on("annotationeditormodechanged", e => {
        editorMode = e.mode;
        scheduleCheck();
        setTimeout(() => applyToolDefaults(e.mode), 0);
      });
      // F21 (internal 18): a change of pages (move, delete, cut, copy, paste, undo).
      bus.on("pagesedited", () => {
        updatePagesState();
        scheduleCheck();
      });
      // The Delete key in the pages panel never deletes an annotation of the document (pdf.js's editors listen on the window):
      // after the thumbnails' own handler, before the window.
      document.getElementById("viewsManager")?.addEventListener("keydown", e => {
        if (e.key === "Delete" || e.key === "Backspace") e.stopPropagation();
      });
      bus.on("pagechanging", e => {
        if (loaded && Number.isInteger(e.pageNumber)) post({ type: "lastPage", page: e.pageNumber });
      });
      // F23: the document scrollbar follows the scroll mode at once (setDocBarOn), the rest once per frame while it is shown.
      bus.on("scrollmodechanged", e => {
        setDocBarOn(pageModeShown(e.mode));
        scheduleDocBar();
      });
      bus.on("documentinit", scheduleDocBar);
      const followDocBar = () => {
        if (docBarOn || app.pdfViewer.scrollMode === PageScrollMode) scheduleDocBar();
      };
      // presentationmodechanged: hidden during presentation mode (pdf.js uses "page" mode for it), shown again after it.
      for (const name of ["spreadmodechanged", "pagechanging", "scalechanging", "pagesedited", "presentationmodechanged"])
        bus.on(name, followDocBar);
      app.pdfViewer.container.addEventListener("scroll", followDocBar, { passive: true });
      const pref = (name, value) => { if (byUser()) post({ type: "pref", name, value }); };
      bus.on("scrollmodechanged", e => pref("scrollMode", e.mode));
      bus.on("spreadmodechanged", e => pref("spreadMode", e.mode));
      bus.on("sidebarviewchanged", e => pref("sidebarView", e.view));
      bus.on("scalechanging", e => pref("defaultZoom", e.presetValue && ["auto", "page-actual", "page-fit", "page-width"].includes(e.presetValue)
        ? e.presetValue : clamp(e.scale * 100, 10, 1000)));
      bus.on("switchannotationeditorparams", e => {
        scheduleCheck();
        // With a selected editor, the change recolours that annotation only: not a new tool default.
        const name = toolParams[e.type];
        const value = name && !editorSelected && !synthetic && toolValue(name, e.value);
        if (value !== null && value !== undefined && value !== false) pref(name, value);
      });
    });

    // F11 tool defaults (internal 13): given to pdf.js when the tool is first turned on (FREETEXT 3, INK 15, HIGHLIGHT 9), through
    // its toolbar inputs, with no editor selected; never by switching tools. The inputs show them as soon as the button is pressed.
    const toolInputs = { 3: [["editorFreeTextFontSize", "freeTextSize"], ["editorFreeTextColor", "freeTextColor"]],
      15: [["editorInkColor", "inkColor"], ["editorInkThickness", "inkThickness"]] };
    const toolsToApply = new Set([3, 15, 9]);
    const wantedInputs = mode => (toolInputs[mode] ?? []).filter(([, name]) => prefs[name] !== undefined)
      .map(([id, name]) => [document.getElementById(id), toolValue(name, prefs[name])]).filter(([el, v]) => el && v !== null);
    window.addEventListener("click", e => {
      const mode = e.target instanceof Element && { editorFreeTextButton: 3, editorInkButton: 15 }[e.target.closest("button")?.id];
      if (mode && toolsToApply.has(mode)) for (const [el, v] of wantedInputs(mode)) el.value = String(v);
    }, true);
    function applyToolDefaults(mode) {
      if (!toolsToApply.has(mode) || document.querySelector(".selectedEditor")) return; // a selected editor would be recoloured
      toolsToApply.delete(mode);
      synthetic = true;
      try {
        for (const [el, v] of wantedInputs(mode)) {
          el.value = String(v);
          el.dispatchEvent(new Event("input", { bubbles: true }));
        }
        const highlight = mode === 9 && toolValue("highlightColor", prefs.highlightColor);
        if (highlight) app.eventBus.dispatch("switchannotationeditorparams", { source: null, type: 31, value: highlight });
      } finally {
        synthetic = false;
      }
    }

    // ---- Host -> page ----
    async function save(id) {
      if (requestId) {
        post({ type: "saveFailed", requestId: id, reason: "pdfjsError" });
        return;
      } // busy: answer, never silence
      requestId = id;
      try {
        commitEditing();
        await new Promise(r => setTimeout(r, 0));
        const doc = app.pdfDocument;
        if (!doc) {
          post({ type: "saveFailed", requestId: id, reason: "noDocument" });
          requestId = 0;
          return;
        }
        saving = true;
        try {
          // Exactly what these bytes contain: the annotations, never a changed page order (written by the host only, with qpdf).
          savingAnnotationsHash = annotationsHash();
          savingHash = savingAnnotationsHash === null ? null : savingAnnotationsHash + "|p:";
          bytes = doc.annotationStorage.size > 0 ? await doc.saveDocument() : await doc.getData();
        } finally {
          saving = false;
        }
        if (bytes.length > 1 << 30) {
          bytes = null;
          post({ type: "saveFailed", requestId: id, reason: "tooLarge" });
          requestId = 0;
          return;
        }
        post({ type: "saveReady", requestId: id, size: bytes.length });
      } catch {
        bytes = null;
        savingHash = null;
        requestId = 0;
        post({ type: "saveFailed", requestId: id, reason: "pdfjsError" });
      } finally {
        check(); // a change made while the bytes were produced is reported after saveReady: the tab stays modified
      }
    }

    // F7: the host's image, by opaque URL, centred in the visible part of the current page, then given the
    // size computed by the host (SignatureSize.Default) around the same centre (internal 6). Resized only without view rotation.
    async function insertSignature(id, url, widthPt, heightPt, maxWidthPt, maxHeightPt) {
      if (busy) {
        post({ type: "signatureInserted", requestId: id, ok: false }); // a page operation of the host is running (F21)
        return;
      }
      let ok = false;
      const bus = app.eventBus, wait = ms => new Promise(r => setTimeout(r, ms));
      const { AnnotationEditorType: types, AnnotationEditorParamsType: params } = lib;
      let onMode = null;
      try {
        const storage = app.pdfDocument.annotationStorage;
        // Bounded by elapsed time, not by a count of timer ticks (a hidden tab throttles timers): 10 s for the layer, 20 s in
        // all, within the host's 30 s (DocumentTab.InsertTimeout).
        const started = performance.now();
        const within = ms => performance.now() - started < ms;
        while (!policyReceived && within(10000)) await wait(50); // the host's policy follows loaded by a few ms
        // The current page's editor layer exists only once that page has been rendered: a CREATE sent before is lost
        // (Sign clicked right after opening).
        const layer = () => document.querySelector(`.page[data-page-number="${app.page}"] .annotationEditorLayer`);
        while (!layer() && within(10000)) await wait(50);
        const before = new Set([...storage].map(([key]) => key));
        const modeChanged = new Promise(r => {
          onMode = r;
          bus.on("annotationeditormodechanged", onMode);
        });
        bus.dispatch("switchannotationeditormode", { source: null, mode: types.STAMP });
        await Promise.race([modeChanged, wait(1000)]); // no event when the image tool is already on
        bus.off("annotationeditormodechanged", onMode);
        onMode = null;
        bus.dispatch("switchannotationeditorparams", { source: null, type: params.CREATE, value: { bitmapUrl: url } });
        while (!ok && within(20000)) {
          await wait(50);
          const ed = [...storage].map(([, v]) => v).find(v => !before.has(v.id) && v.width && v.div);
          if (!ed) continue;
          ok = true;
          if (ed.rotation % 180 !== 0) break;
          const [pw, ph] = ed.pageDimensions, cx = ed.x + ed.width / 2, cy = ed.y + ed.height / 2, ratio = (ed.height * ph) / (ed.width * pw);
          // Shown rotated (EXIF orientation): the host's header size has the other orientation; same rule on the shown ratio.
          if (ratio > 1 !== heightPt > widthPt) {
            widthPt = Math.min(maxWidthPt, maxHeightPt / ratio);
            heightPt = widthPt * ratio;
          }
          ed.width = widthPt / pw;
          ed.height = heightPt / ph;
          ed.x = cx - ed.width / 2;
          ed.y = cy - ed.height / 2;
          ed.setDims();
          ed.fixAndSetPosition();
        }
      } catch {
        ok = false;
      }
      if (onMode) bus.off("annotationeditormodechanged", onMode);
      check();
      post({ type: "signatureInserted", requestId: id, ok });
    }
    webview.addEventListener("message", e => {
      const m = e.data;
      if (!m || m.v !== 1 || typeof m.type !== "string") return;
      if (m.type === "saveRequest" && Number.isInteger(m.requestId)) save(m.requestId);
      else if (m.type === "saveCompleted" && m.requestId === requestId) {
        if (m.ok === true && savingHash !== null) savedHash = reportedHash = savingHash;
        if (m.ok === true && savingAnnotationsHash !== null) savedAnnotationsHash = savingAnnotationsHash;
        bytes = null;
        savingHash = null;
        savingAnnotationsHash = null;
        requestId = 0;
        check();
      }
      // F21: the page order for the host, and the signature warning of a signed document.
      else if (m.type === "pageOrderRequest" && Number.isInteger(m.requestId) && ["save", "flatten", "export", "insert", "rotate"].includes(m.purpose))
        pageOrder(m.requestId, m.purpose);
      // The host's policy for this load (F21), confirmed with its seq (the tests wait for it rather than sleep).
      else if (m.type === "pagesPolicy" && Number.isInteger(m.seq) && m.seq >= 1 && typeof m.locked === "boolean"
        && typeof m.workingCopy === "boolean" && typeof m.busy === "boolean" && loaded) {
        pagesLocked = m.locked;
        workingCopy = m.workingCopy;
        policyReceived = true;
        document.documentElement.dataset.versoPolicy = "applied";
        setBusy(m.busy);
        post({ type: "pagesPolicyApplied", seq: m.seq });
      }
      else if (m.type === "textMode") {
        editText.classList.toggle("toggled", m.on === true);
        editText.setAttribute("aria-pressed", String(m.on === true));
      }
      // Close-time check: reports a pending change, then always answers (the host asks to save without an answer).
      else if (m.type === "checkModified" && Number.isInteger(m.seq) && m.seq >= 1) {
        if (loaded) {
          check();
          post({ type: "checked", seq: m.seq });
        }
      }
      else if (m.type === "insertSignature" && Number.isInteger(m.requestId) && typeof m.url === "string" && m.url.startsWith("/signature/")
        && [m.widthPt, m.heightPt, m.maxWidthPt, m.maxHeightPt].every(Number.isFinite) && loaded)
        insertSignature(m.requestId, m.url, m.widthPt, m.heightPt, m.maxWidthPt, m.maxHeightPt);
      else if (m.type === "ocrPage" && Number.isInteger(m.requestId) && [m.page, m.maxSide, m.maxPixels].every(n => Number.isInteger(n) && n >= 1))
        ocrPage(m.requestId, m.page, m.maxSide, m.maxPixels);
      else if (m.type === "ocrEnd") ocrPicture = null;
      else if (m.type === "goToPage" && Number.isInteger(m.page)) {
        if (initialized) goTo(m.page);
        else pendingPage = m.page;
      }
    });
    // F21: save or flatten (changed pages only: notAltered otherwise), insert (the current order), rotate (the current order, the
    // pages to turn as negative numbers) or export (the selected positions, as source pages). Never with an unsaved annotation or form value: the host writes from the saved version.
    // The list goes as little-endian 32-bit integers in the host's shared buffer.
    function pageOrder(id, purpose) {
      const fail = reason => post({ type: "pageOrderFailed", requestId: id, reason });
      setBusy(true); // until the next load or the host's pagesPolicy {busy: false}, whatever the answer (F21)
      check(); // a change not reported yet is reported before the answer (the host compares what came after)
      orderRequest = 0; // one request at a time on the host's side: a new one ends the previous one
      orderBytes = null;
      if (requestId || !loaded) {
        fail("pdfjsError");
        return;
      }
      try {
        const m = mapping();
        if ((purpose === "save" || purpose === "flatten") && m === null) {
          fail("notAltered");
          return;
        }
        // An editor saved earlier is in the saved version: it only matters with changed pages (which cannot coexist with it).
        if (annotationsHash() !== savedAnnotationsHash || typing() || (purpose !== "export" && (purpose !== "rotate" || m) && hasEditor())) {
          fail("annotations");
          return;
        }
        let pages;
        if (purpose === "export") {
          pages = exportPositions.filter(p => p >= 1 && p <= shownPages()).map(p => m ? m[p - 1] : p);
          if (pages.length === 0) {
            fail("noSelection");
            return;
          }
        } else
          pages = m ?? Array.from({ length: shownPages() }, (_, i) => i + 1);
        if (purpose === "rotate") {
          const turned = new Set(rotatePositions);
          pages = pages.map((p, i) => turned.has(i + 1) ? -p : p);
          if (!pages.some(p => p < 0)) {
            fail("noSelection");
            return;
          }
        }
        const buffer = new Uint8Array(pages.length * 4);
        const view = new DataView(buffer.buffer);
        pages.forEach((p, i) => view.setInt32(i * 4, p, true));
        orderRequest = id;
        orderBytes = buffer;
        post({ type: "pageOrderReady", requestId: id, count: pages.length });
      } catch {
        orderRequest = 0;
        orderBytes = null;
        fail("pdfjsError");
      }
    }

    // F27: the picture of a page without text, for the host to read: 300 dpi within its limits, grey, the page's own content only (no
    // annotation, no page colours). The page stays locked until the host is done: what it writes starts from the saved version.
    async function ocrPage(id, number, maxSide, maxPixels) {
      const picture = { id, grey: null };
      const answer = message => {
        if (ocrPicture === picture) post({ requestId: id, ...message });
      };
      ocrPicture = picture;
      setBusy(true);
      check();
      if (!loaded || requestId) {
        answer({ type: "ocrPageFailed", reason: "failed" });
        return;
      }
      if (mapping() !== null || annotationsHash() !== savedAnnotationsHash || typingFreeText()) {
        answer({ type: "ocrPageFailed", reason: "unsaved" });
        return;
      }
      const canvas = document.createElement("canvas");
      try {
        const page = await app.pdfDocument.getPage(number);
        if ((await page.getTextContent()).items.some(item => item.str?.trim())) {
          answer({ type: "ocrPageFailed", reason: "hasText" });
          return;
        }
        const unit = page.getViewport({ scale: 1 });
        const scale = Math.min(300 / 72, maxSide / Math.max(unit.width, unit.height), Math.sqrt(maxPixels / (unit.width * unit.height)));
        const width = Math.max(1, Math.floor(unit.width * scale)), height = Math.max(1, Math.floor(unit.height * scale));
        canvas.width = width;
        canvas.height = height;
        const context = canvas.getContext("2d", { willReadFrequently: true });
        await page.render({
          canvas,
          canvasContext: context,
          viewport: page.getViewport({ scale }),
          background: "#ffffff",
          intent: "print",
          annotationMode: lib.AnnotationMode.DISABLE,
        }).promise;
        const grey = new Uint8Array(width * height);
        for (let y = 0; y < height; y += 256) {
          const { data } = context.getImageData(0, y, width, Math.min(256, height - y));
          for (let from = 0, to = y * width; from < data.length; from += 4)
            grey[to++] = (data[from] * 77 + data[from + 1] * 150 + data[from + 2] * 29) >> 8;
        }
        page.cleanup(); // a long scan would otherwise stay decoded in memory, page after page
        picture.grey = grey;
        answer({ type: "ocrPageReady", width, height });
      } catch {
        answer({ type: "ocrPageFailed", reason: "failed" });
      } finally {
        canvas.width = canvas.height = 0;
      }
    }

    // The host's shared buffer for the bytes of saveReady (no base64, no copy through JSON), for a page order (kind pageOrder) or for the
    // picture of a page (kind ocrPage).
    webview.addEventListener("sharedbufferreceived", e => {
      const buffer = e.getBuffer();
      const data = e.additionalData;
      if (data && data.kind === "textEdit") return; // F24: taken by textedit.js
      if (data && data.kind === "redactPage") return; // F28: taken by redact.js
      if (data && data.kind === "pageOrder") {
        const id = orderRequest;
        const ok = orderBytes && id && data.requestId === id && buffer.byteLength === orderBytes.length;
        if (ok) new Uint8Array(buffer).set(orderBytes);
        webview.releaseBuffer(buffer);
        orderRequest = 0;
        orderBytes = null;
        if (ok) post({ type: "pageOrderWritten", requestId: id });
        return;
      }
      if (data && data.kind === "ocrPage") {
        const ok = ocrPicture?.grey && data.requestId === ocrPicture.id && buffer.byteLength === ocrPicture.grey.length;
        if (ok) new Uint8Array(buffer).set(ocrPicture.grey);
        webview.releaseBuffer(buffer);
        ocrPicture = null;
        if (ok) post({ type: "ocrPageWritten", requestId: data.requestId });
        return;
      }
      if (bytes && data && data.requestId === requestId && buffer.byteLength === bytes.length) {
        new Uint8Array(buffer).set(bytes);
        webview.releaseBuffer(buffer);
        post({ type: "saveWritten", requestId });
      } else webview.releaseBuffer(buffer);
    });
  }, { once: true });
})
