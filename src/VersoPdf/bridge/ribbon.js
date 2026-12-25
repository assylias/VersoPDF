// F29: the page's side of the window's ribbon. Injected after bridge.js, only when the window shows the ribbon (always, but for the test mode).
// No pdf.js file is modified; displays no text. This file is a function expression: the host appends "();".
//
// pdf.js's own bar is hidden, not removed: a command of the ribbon presses the button pdf.js and bridge.js already have for it, so that every
// rule of theirs holds (page changes not saved, a running operation, an annotated or signed document, areas marked to black out), and the
// host explains a refusal as it always does. The page reports what the ribbon shows (viewState), at most every StateDelayMs.
//
// pdf.js internals used (no. 32 in the list of bridge.js): E-PJ-25
(() => {
  "use strict";
  if (window.top !== window || location.pathname !== "/pdfjs/web/viewer.html" || window.versoRibbon) return;
  const webview = window.chrome.webview;
  const post = msg => webview.postMessage({ v: 1, ...msg });
  const byId = id => document.getElementById(id);
  const StateDelayMs = 40;

  // The bar takes no room; what opens from it and has no place in the ribbon (pages panel, find bar) stays.
  const sheet = new CSSStyleSheet();
  sheet.replaceSync(":root{--toolbar-height:0px!important}"
    + ".toolbar,#toolbarContainer{height:0!important;min-height:0!important;border:0!important;box-shadow:none!important;background:none!important}"
    + "#toolbarContainer{visibility:hidden}"
    + "#secondaryToolbar,.editorParamsToolbar,#loadingBar{display:none!important}"
    + "#findbar{visibility:visible;position:fixed!important;inset:10px 24px auto auto!important;height:auto!important;max-width:calc(100vw - 48px);"
    + "--toolbar-height:32px;border-radius:8px;padding:5px 7px;z-index:30000}"
    + "#findbar::before,#findbar::after{display:none!important}");
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

  document.addEventListener("webviewerloaded", () => {
    const app = window.PDFViewerApplication;
    const lib = globalThis.pdfjsLib;
    const { AnnotationEditorType: types, AnnotationEditorParamsType: params } = lib;
    const toolNames = { [types.HIGHLIGHT]: "highlight", [types.FREETEXT]: "text", [types.INK]: "draw", [types.STAMP]: "image" };
    const toolButtons = { highlight: "editorHighlightButton", text: "editorFreeTextButton", draw: "editorInkButton", image: "editorStampButton" };
    const fits = ["auto", "page-actual", "page-fit", "page-width"];
    const sideViews = { outlinesViewMenu: 1, attachmentsViewMenu: 2, layersViewMenu: 4 };
    let loaded = false;
    let mode = 0;
    let editing = {};
    let commentNext = false; // "Comment" without a selection: the next text selected gets one
    let timer = 0;
    let sent = "";

    // ---- What the ribbon shows ----
    const shownPages = () => app.pdfDocument?.pagesMapper?.pagesNumber ?? app.pagesCount; // as bridge.js (internal 17)
    const boxes = () => [...document.querySelectorAll("#thumbnailsView .thumbnail > input[type=checkbox]")];
    const boxOf = page => document.querySelector(`#thumbnailsView .thumbnail[page-number="${page}"] > input[type=checkbox]`);
    const undoBar = () => {
      const bar = byId("viewsManagerStatusUndo");
      return bar && !bar.classList.contains("hidden") ? byId("viewsManagerStatusUndoButton") : null;
    };
    const textSelection = () => {
      const selection = document.getSelection();
      if (!selection || selection.isCollapsed || !selection.anchorNode) return null;
      const anchor = selection.anchorNode.nodeType === Node.TEXT_NODE ? selection.anchorNode.parentElement : selection.anchorNode;
      return anchor?.closest?.(".textLayer") ? selection : null;
    };
    const state = () => {
      const viewer = app.pdfViewer;
      const side = app.viewsManager;
      const fit = viewer.currentScaleValue;
      const tool = toolNames[mode] ?? "none";
      const ticked = boxes().filter(box => box.checked);
      return {
        page: Math.max(1, app.page),
        pages: Math.max(1, shownPages()),
        zoom: Math.min(1000, Math.max(10, Math.round(viewer.currentScale * 100))),
        fit: fits.includes(fit) ? fit : "custom",
        tool: tool === "highlight" && commentNext ? "comment" : tool,
        hand: app.pdfCursorTools?.activeTool === 1,
        scroll: Math.min(3, Math.max(0, viewer.scrollMode)),
        spread: Math.min(2, Math.max(0, viewer.spreadMode)),
        side: side?.isOpen ? side.active : 0,
        views: Object.entries(sideViews).reduce((sum, [id, bit]) => sum + (byId(id)?.disabled === false ? bit : 0), 0),
        ticked: ticked.length,
        tickedPage: Number(ticked[0]?.parentElement?.getAttribute("page-number") ?? 0),
        undo: !!editing.hasSomethingToUndo || undoBar() !== null,
        redo: !!editing.hasSomethingToRedo,
        selected: !!editing.hasSelectedEditor,
        paste: document.querySelector("#thumbnailsView .thumbnailPasteButton") !== null,
      };
    };
    const report = () => {
      timer = 0;
      if (!loaded || !app.pdfDocument) return;
      const now = state();
      const text = JSON.stringify(now);
      if (text === sent) return;
      sent = text;
      post({ type: "viewState", ...now });
    };
    const changed = () => {
      if (!timer) timer = setTimeout(report, StateDelayMs);
    };

    // ---- Commands ----
    // A click of the mouse (detail 1): after one of the keyboard, pdf.js puts a text or an image on the page by itself.
    const press = id => {
      const button = byId(id);
      if (button && !button.disabled) button.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 }));
    };
    const bus = () => app.eventBus;
    const locked = () => document.documentElement.dataset.versoAnnotate === "locked";
    const nextTask = () => new Promise(resolve => setTimeout(resolve, 0));
    const setParam = (type, value) => {
      if (Number.isInteger(type)) bus().dispatch("switchannotationeditorparams", { source: null, type, value });
    };
    // The tool with the options of the ribbon (the host keeps them), given once pdf.js has its own in place (F11, internal 13 of bridge.js).
    const turnOn = async (tool, options) => {
      if (toolNames[mode] !== tool) {
        const on = new Promise(resolve => {
          const done = e => {
            if (toolNames[e.mode] !== tool) return;
            bus().off("annotationeditormodechanged", done);
            resolve(true);
          };
          bus().on("annotationeditormodechanged", done);
          setTimeout(() => {
            bus().off("annotationeditormodechanged", done);
            resolve(false);
          }, 5000);
        });
        press(toolButtons[tool]);
        if (locked() || !await on) return false;
        await nextTask();
        await nextTask();
      }
      for (const [type, value] of options) setParam(type, value);
      return true;
    };
    const turnOff = () => {
      commentNext = false;
      if (mode !== types.NONE) bus().dispatch("switchannotationeditormode", { source: null, mode: types.NONE });
    };
    // Highlight and Comment act on the text selected, else wait for the next selection.
    const mark = async (comment, options) => {
      const active = toolNames[mode] === "highlight" && commentNext === comment;
      if (active && !textSelection()) {
        turnOff();
        return;
      }
      commentNext = comment;
      if (!await turnOn("highlight", options)) {
        commentNext = false;
        return;
      }
      if (textSelection()) bus().dispatch("editingaction", { source: null, name: comment ? "commentSelection" : "highlightSelection" });
    };
    // Before pdf.js's own listener, which would highlight without a comment.
    window.addEventListener("pointerup", e => {
      if (commentNext && e.button === 0 && toolNames[mode] === "highlight" && textSelection())
        bus().dispatch("editingaction", { source: null, name: "commentSelection" });
    }, true);

    // Page commands act on the pages ticked in the panel, else on the page shown: ticked for the time of the command.
    const onPages = async (id, keep) => {
      let own = null;
      if (!boxes().some(box => box.checked)) {
        own = boxOf(app.page);
        own?.click();
        if (!own?.checked) return; // refused, and said why (bridge.js), or no such page
        await nextTask(); // the items of the menu follow the selection
      }
      press(id);
      if (!keep && own?.isConnected && own.checked) {
        own.click();
      }
    };
    // A right click on a thumbnail (or the menu key on one) shows that page and asks the window for its pages menu, the ribbon's page commands
    // (F21): they then act on that page, or on every page ticked when it is one of them, so a page outside the pages ticked unticks them.
    // Device pixels in the view; the browser's own menu stays off (S4). The window's menu never sees the page's mouse and keys: a click, the
    // wheel or Esc in the page closes it.
    let pagesMenuShown = false;
    const dismissPagesMenu = () => {
      if (!pagesMenuShown) return;
      pagesMenuShown = false;
      post({ type: "pagesMenuDismiss" });
    };
    for (const type of ["pointerdown", "wheel"]) window.addEventListener(type, dismissPagesMenu, true);
    window.addEventListener("keydown", e => {
      if (e.key === "Escape") dismissPagesMenu();
    }, true);
    window.addEventListener("contextmenu", e => {
      const thumbnail = e.target instanceof Element ? e.target.closest("#thumbnailsView .thumbnail[page-number]") : null;
      if (!thumbnail || !loaded) return;
      e.preventDefault();
      const page = Number(thumbnail.getAttribute("page-number"));
      // An untick passes the guards of a tick: refused at level none, it would ask to save first. The ticks then stay: every command is
      // refused anyway, and says why.
      if (!boxOf(page)?.checked && document.documentElement.dataset.versoPages !== "none") {
        for (const box of boxes().filter(b => b.checked)) box.click();
      }
      if (app.page !== page) app.page = page;
      post({ type: "pagesMenu", x: Math.max(0, Math.round(e.clientX * devicePixelRatio)), y: Math.max(0, Math.round(e.clientY * devicePixelRatio)) });
      pagesMenuShown = true;
    }, true);
    const showSide = view => {
      const side = app.viewsManager;
      if (!side) return;
      if (view === 0 || side.isOpen && side.active === view) side.close();
      else side.switchView(view, true);
    };
    const commands = {
      select: () => {
        turnOff();
        bus().dispatch("switchcursortool", { source: null, tool: 0 });
      },
      hand: () => {
        turnOff();
        bus().dispatch("switchcursortool", { source: null, tool: 1 });
      },
      highlight: m => mark(false, m.options),
      comment: m => mark(true, m.options),
      text: m => toolNames[mode] === "text" ? turnOff() : turnOn("text", m.options),
      draw: m => toolNames[mode] === "draw" ? turnOff() : turnOn("draw", m.options),
      // Needs a click of the user for the file picker of the browser: run by the host with one (DocumentTab.RunAsClickAsync).
      image: async () => {
        if (await turnOn("image", [])) setParam(params.CREATE, null);
      },
      option: m => setParam(m.value, m.option),
      find: () => {
        app.findBar?.open();
      },
      print: () => press("printButton"),
      properties: () => press("documentProperties"),
      undo: () => {
        const pages = undoBar();
        if (pages) pages.click();
        else bus().dispatch("editingaction", { source: null, name: "undo" });
      },
      redo: () => bus().dispatch("editingaction", { source: null, name: "redo" }),
      scroll: m => bus().dispatch("switchscrollmode", { source: null, mode: m.value }),
      spread: m => bus().dispatch("switchspreadmode", { source: null, mode: m.value }),
      side: m => showSide(m.value),
      showSide: m => {
        if (!app.viewsManager?.isOpen || app.viewsManager.active !== m.value) showSide(m.value);
      },
      fit: m => {
        app.pdfViewer.currentScaleValue = fits[m.value] ?? "auto";
      },
      zoom: m => {
        app.pdfViewer.currentScaleValue = String(m.value / 100);
      },
      zoomIn: () => bus().dispatch("zoomin", { source: null }),
      zoomOut: () => bus().dispatch("zoomout", { source: null }),
      page: m => {
        app.page = m.value;
      },
      firstPage: () => bus().dispatch("firstpage", { source: null }),
      previousPage: () => bus().dispatch("previouspage", { source: null }),
      nextPage: () => bus().dispatch("nextpage", { source: null }),
      lastPage: () => {
        app.page = Math.max(1, shownPages());
      },
      viewLeft: () => bus().dispatch("rotateccw", { source: null }),
      viewRight: () => bus().dispatch("rotatecw", { source: null }),
      leaveFullScreen: () => {
        if (document.fullscreenElement) document.exitFullscreen();
      },
      present: () => bus().dispatch("presentationmode", { source: null }), // as image: full screen needs a click of the user
      insert: () => press("viewsManagerAddFileButton"),
      delete: () => onPages("viewsManagerStatusActionDelete"),
      cut: () => onPages("viewsManagerStatusActionCut"),
      copy: () => onPages("viewsManagerStatusActionCopy"),
      paste: () => document.querySelector(`#thumbnailsView .thumbnail[page-number="${app.page}"] .thumbnailPasteButton:last-of-type`)?.click(),
      extract: () => onPages("viewsManagerStatusActionExport"),
      turnLeft: () => onPages("versoRotateLeft"),
      turnRight: () => onPages("versoRotateRight"),
    };
    const run = m => {
      if (!loaded || !Object.hasOwn(commands, m.command)) return;
      document.dispatchEvent(new CustomEvent("versocommand", { detail: m.command })); // a choice of the user (F11, byUser of bridge.js; F21, the page commands move the view)
      Promise.resolve(commands[m.command]({ options: [], ...m })).finally(changed);
    };
    webview.addEventListener("message", e => {
      const m = e.data;
      if (m && m.v === 1 && m.type === "ribbon" && typeof m.command === "string") run(m);
    });
    // The page is being replaced: the host listens to the next one.
    window.addEventListener("pagehide", () => {
      loaded = false;
    });
    window.versoRibbon = run; // for a command the host runs as a click of the user

    app.initializedPromise.then(() => {
      const on = (name, act) => app.eventBus.on(name, act);
      on("documentloaded", () => {
        loaded = true;
        changed();
      });
      on("annotationeditormodechanged", e => {
        mode = e.mode;
        if (toolNames[mode] !== "highlight") commentNext = false;
        changed();
      });
      on("editingstateschanged", e => {
        editing = { ...editing, ...e.details };
        changed();
      });
      for (const name of ["pagechanging", "scalechanging", "scrollmodechanged", "spreadmodechanged", "sidebarviewchanged", "cursortoolchanged", "pagesedited", "documentinit",
        "outlineloaded", "attachmentsloaded", "layersloaded"])
        on(name, changed);
      for (const name of ["click", "keyup", "change"]) document.addEventListener(name, changed);
    });
  }, { once: true });
})
