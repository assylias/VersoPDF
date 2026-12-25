// F24: editing a paragraph of existing text. Injected by the host the first time text editing is turned on, never at startup.
// The page finds the paragraph (pdf.js's public text content), lets the user type over it, and takes the paragraph's own text
// commands out of the page's content stream; every other command stays byte for byte. The host writes the file (qpdf) and asks
// the page to draw it before and after (verify). Displays no text: a refusal is a reason code, the host words it.
(() => {
  "use strict";
  if (window.versoTextEdit) return;
  const webview = window.chrome.webview;
  const post = msg => webview.postMessage({ v: 1, ...msg });
  const app = window.PDFViewerApplication;
  const lib = globalThis.pdfjsLib;

  // ---- Content streams (ISO 32000-2, 7.8 and 9.4) ----

  const Identity = [1, 0, 0, 1, 0, 0];
  // m applied first, then n.
  const multiply = (m, n) => [
    m[0] * n[0] + m[1] * n[2], m[0] * n[1] + m[1] * n[3],
    m[2] * n[0] + m[3] * n[2], m[2] * n[1] + m[3] * n[3],
    m[4] * n[0] + m[5] * n[2] + n[4], m[4] * n[1] + m[5] * n[3] + n[5],
  ];
  const isSpace = c => c === 32 || c === 10 || c === 13 || c === 9 || c === 12 || c === 0;
  const isDelimiter = c => c === 40 || c === 41 || c === 60 || c === 62 || c === 91 || c === 93 || c === 123 || c === 125 || c === 47 || c === 37;
  const isRegular = c => !isSpace(c) && !isDelimiter(c);

  // Every text-showing command of a content stream: its byte range, its origin in the page's user space and its text state.
  // A command not placed by the stream itself (it follows another one) has the chain of the one it follows: they go together.
  // A paragraph edited before is one block (operator "block"), described by its own marked content: TextEditWriter.AddTextAsync.
  // Null: not understood; nothing is then edited.
  function scan(data) {
    const length = data.length;
    const shows = [];
    const stack = [];
    let state = { ctm: Identity, font: "", size: 0, leading: 0, rise: 0, render: 0, fill: [0, 0, 0] };
    let text = null; // {matrix, line}: inside BT ... ET
    let block = null; // an edited paragraph being read: from its BDC to its EMC
    let marks = 0; // marked content opened inside it
    let chain = 0;
    let args = [];
    let start = -1; // first byte of the current command's operands
    let i = 0;

    const ascii = (from, to) => {
      let s = "";
      for (let k = from; k < to; k++) s += String.fromCharCode(data[k]);
      return s;
    };
    const skipString = k => {
      for (let depth = 0; k < length; k++) {
        const c = data[k];
        if (c === 92) k++;
        else if (c === 40) depth++;
        else if (c === 41 && --depth === 0) return k + 1;
      }
      return -1;
    };
    // The end of an inline image's data: EI between white space, followed by what looks like content again.
    const skipImage = k => {
      for (; k + 1 < length; k++) {
        if (data[k] !== 69 || data[k + 1] !== 73 || !isSpace(data[k - 1]) || (k + 2 < length && !isSpace(data[k + 2]))) continue;
        let plain = true;
        for (let j = k + 2; j < Math.min(length, k + 18) && plain; j++) plain = data[j] >= 32 && data[j] < 127 || isSpace(data[j]) && data[j] !== 0;
        if (plain) return k + 2;
      }
      return -1;
    };
    const numbers = count => {
      if (args.length < count) return null;
      const values = args.slice(-count);
      return values.every(v => typeof v === "number" && Number.isFinite(v)) ? values : null;
    };
    const move = (x, y) => {
      text.line = multiply([1, 0, 0, 1, x, y], text.line);
      text.matrix = text.line;
      chain++;
    };
    const show = (operator, from, to) => {
      const m = multiply(multiply([1, 0, 0, 1, 0, state.rise], text.matrix), state.ctm);
      shows.push({ operator, start: from, end: to, chain, x: m[4], y: m[5], matrix: m, font: state.font, size: state.size, render: state.render, fill: state.fill,
        spacing: operator === '"' ? args.slice(0, 2) : null });
    };

    // /VersoText << /Font /Name /Size n /Bold b /Colour [r g b] /Lines [x x1 y ...] >>
    const describe = operands => {
      const after = key => operands[operands.indexOf(key) + 1];
      const list = key => {
        const from = operands.indexOf(key) + 2;
        return operands.slice(from, operands.indexOf("]", from));
      };
      const flat = list("/Lines");
      const lines = [];
      for (let k = 0; k + 2 < flat.length; k += 3) lines.push(flat.slice(k, k + 3));
      const name = String(after("/Font")).slice(1).replace(/#([0-9A-Fa-f]{2})/g, (_, h) => String.fromCharCode(parseInt(h, 16)));
      return { font: "", local: name, size: after("/Size"), bold: after("/Bold") === "true", fill: list("/Colour"), lines };
    };

    while (i < length) {
      const c = data[i];
      if (isSpace(c)) {
        i++;
        continue;
      }
      if (c === 37) {
        while (i < length && data[i] !== 10 && data[i] !== 13) i++;
        continue;
      }
      if (start < 0) start = i;
      if (c === 40) {
        i = skipString(i);
        if (i < 0) return null;
        args.push("string");
        continue;
      }
      if (c === 60 && data[i + 1] !== 60) {
        while (i < length && data[i] !== 62) i++;
        i++;
        args.push("string");
        continue;
      }
      if (c === 91 || c === 93 || c === 123 || c === 125) {
        args.push(String.fromCharCode(c));
        i++;
        continue;
      }
      if (c === 60 || c === 62) {
        args.push("<>");
        i += 2;
        continue;
      }
      if (c === 41) return null;
      const from = i;
      i++;
      while (i < length && isRegular(data[i])) i++;
      const word = ascii(from, i);
      if (c === 47) {
        args.push(word);
        continue;
      }
      if (c >= 48 && c <= 57 || c === 43 || c === 45 || c === 46) {
        args.push(parseFloat(word));
        continue;
      }
      if (word === "true" || word === "false" || word === "null") {
        args.push(word);
        continue;
      }
      // An operator.
      let v;
      switch (word) {
        case "q":
          stack.push(state);
          break;
        case "Q":
          if (stack.length) state = stack.pop();
          break;
        case "cm":
          if (!(v = numbers(6))) return null;
          state = { ...state, ctm: multiply(v, state.ctm) };
          break;
        case "BT":
          text = { matrix: Identity, line: Identity };
          chain++;
          break;
        case "ET":
          text = null;
          break;
        case "Tf":
          if (!(v = numbers(1)) || typeof args[args.length - 2] !== "string") return null;
          state = { ...state, font: args[args.length - 2], size: v[0] };
          break;
        case "TL":
          if (!(v = numbers(1))) return null;
          state = { ...state, leading: v[0] };
          break;
        case "Ts":
          if (!(v = numbers(1))) return null;
          state = { ...state, rise: v[0] };
          break;
        case "Tr":
          if (!(v = numbers(1))) return null;
          state = { ...state, render: v[0] };
          break;
        case "g":
          if ((v = numbers(1))) state = { ...state, fill: [v[0], v[0], v[0]] };
          break;
        case "rg":
          if ((v = numbers(3))) state = { ...state, fill: v };
          break;
        case "k": case "cs": case "sc": case "scn":
          state = { ...state, fill: null }; // the colour is then read from the drawn page
          break;
        case "gs":
          break;
        case "Tm":
          if (!text || !(v = numbers(6))) return null;
          text.matrix = text.line = v;
          chain++;
          break;
        case "Td": case "TD":
          if (!text || !(v = numbers(2))) return null;
          if (word === "TD") state = { ...state, leading: -v[1] };
          move(v[0], v[1]);
          break;
        case "T*":
          if (!text) return null;
          move(0, -state.leading);
          break;
        case "Tj": case "TJ":
          if (!text) return null;
          show(word, start, i);
          break;
        case "'": case '"':
          if (!text) return null;
          move(0, -state.leading);
          show(word, start, i);
          break;
        case "BMC": case "BDC":
          if (block) marks++;
          else if (word === "BDC" && args[0] === "/VersoText") {
            block = { operator: "block", start, chain: ++chain, matrix: Identity, render: 0, spacing: null, ...describe(args) };
            marks = 0;
          }
          break;
        case "EMC":
          if (block && marks-- === 0) {
            block.end = i;
            if (!block.lines.length) return null;
            [block.x, , block.y] = block.lines[0];
            shows.push(block);
            block = null;
          }
          break;
        case "ID":
          i = skipImage(i + 1);
          if (i < 0) return null;
          break;
      }
      args = [];
      start = -1;
    }
    return shows;
  }

  // The stream without the given commands. What they also did to the text state stays: ' and " move to the next line, and "
  // sets the spacings.
  function withoutShows(data, removed) {
    const parts = [];
    let last = 0;
    for (const s of [...removed].sort((a, b) => a.start - b.start)) {
      parts.push(data.subarray(last, s.start));
      const kept = s.operator === "'" ? "T*" : s.operator === '"' ? `${s.spacing[0]} Tw ${s.spacing[1]} Tc T*` : "";
      parts.push(new TextEncoder().encode(kept + " "));
      last = s.end;
    }
    parts.push(data.subarray(last));
    const result = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let at = 0;
    for (const p of parts) {
      result.set(p, at);
      at += p.length;
    }
    return result;
  }

  // ---- The paragraph under a point ----

  const isUpright = m => m[0] > 0 && m[3] > 0 && Math.abs(m[1]) < 0.001 * m[0] && Math.abs(m[2]) < 0.001 * m[3];

  // A piece of text that is not horizontal, under the point.
  function turnedAt(item, x, y) {
    const [a, b, , , e, f] = item.transform;
    const length = Math.hypot(a, b);
    if (!item.str?.trim() || isUpright(item.transform) || length === 0) return false;
    const along = ((x - e) * a + (y - f) * b) / length;
    const across = ((y - f) * a - (x - e) * b) / length;
    return along >= 0 && along <= item.width && Math.abs(across) <= length;
  }

  // Is there a drawn line in this box (user space), all along it? Table borders part cells however close their texts are.
  // drawn: the page (draw); without it, nothing is known of its lines.
  function hasRule(drawn, box, vertical) {
    if (!drawn || box.x1 <= box.x0 || box.y1 <= box.y0) return false;
    const b = pixelBox(drawn, box);
    const [outer0, outer1, inner0, inner1] = vertical ? [b.x0, b.x1, b.y0, b.y1] : [b.y0, b.y1, b.x0, b.x1];
    if (inner1 - inner0 < 2) return false;
    const colour = (o, n) => {
      const k = ((vertical ? n : o) * drawn.width + (vertical ? o : n)) * 4;
      return drawn.data[k] << 16 | drawn.data[k + 1] << 8 | drawn.data[k + 2];
    };
    const count = new Map();
    for (let o = outer0; o < outer1; o++) for (let n = inner0; n < inner1; n += 2) count.set(colour(o, n), (count.get(colour(o, n)) ?? 0) + 1);
    const background = [...count].reduce((a, c) => c[1] > a[1] ? c : a, [0xffffff, 0])[0];
    const apart = c => Math.abs((c >> 16) - (background >> 16)) + Math.abs((c >> 8 & 255) - (background >> 8 & 255)) + Math.abs((c & 255) - (background & 255)) > 24;
    for (let o = outer0; o < outer1; o++) {
      let line = 0;
      for (let n = inner0; n < inner1; n++) if (apart(colour(o, n))) line++;
      if (line >= 0.95 * (inner1 - inner0)) return true;
    }
    return false;
  }

  // Lines of horizontal text: pieces on one baseline, close to each other. Another line starts after a wide gap, a vertical rule, or
  // a smaller gap where the rows around also start a text at the same place (a column without borders). Words that one command draws
  // are one line however far apart (justified text in a narrow column), unless a rule parts them: drawnBy, once the content is known.
  function linesOf(items, drawn = null, drawnBy = null) {
    const pieces = items.filter(t => t.str && t.str.trim() && isUpright(t.transform) && t.width > 0)
      .map(t => ({ text: t.str, x0: t.transform[4], x1: t.transform[4] + t.width, y: t.transform[5], size: t.transform[3], font: t.fontName }))
      .sort((a, b) => b.y - a.y || a.x0 - b.x0);
    const rows = [];
    // A raised or lowered piece (exponent) joins the row it sits in. A piece of another size joins only beside the row's pieces: a large
    // title in its own column is not the row of the small lines next to it.
    const alongside = (r, p) => Math.abs(r.size - p.size) <= 0.2 * Math.max(r.size, p.size)
      || r.pieces.some(q => Math.max(q.x0 - p.x1, p.x0 - q.x1) <= 0.5 * Math.max(r.size, p.size));
    for (const p of pieces) {
      const row = rows.find(r => Math.abs(r.y - p.y) <= 0.4 * Math.max(r.size, p.size) && alongside(r, p));
      if (!row) rows.push({ y: p.y, size: p.size, pieces: [p] });
      else {
        row.pieces.push(p);
        if (p.size > row.size) {
          row.size = p.size;
          row.y = p.y;
        }
      }
    }
    const starts = []; // texts that start after a gap: {x, y, row}
    for (const row of rows) {
      row.pieces.sort((a, b) => a.x0 - b.x0);
      row.pieces.forEach((p, k) => {
        if (k > 0 && p.x0 - row.pieces[k - 1].x1 > 0.5 * row.size) starts.push({ x: p.x0, y: row.y, row });
      });
    }
    const lines = [];
    for (const row of rows) {
      let line = null;
      for (const p of row.pieces) {
        const gap = line ? p.x0 - line.x1 : 0;
        const together = line && drawnBy && gap <= 5 * row.size && drawnBy(p) && drawnBy(p) === drawnBy(line.pieces[line.pieces.length - 1]);
        const apart = line && (!together && gap > 0.9 * row.size
          || !together && gap > 0.5 * row.size && starts.some(s => s.row !== row && Math.abs(s.x - p.x0) <= 1 && Math.abs(s.y - row.y) <= 6 * row.size)
          || gap > 0.1 * row.size && hasRule(drawn, { x0: line.x1, x1: p.x0, y0: row.y - 0.1 * row.size, y1: row.y + 0.6 * row.size }, true));
        // A line has the size and baseline of its own largest piece, not of a larger text elsewhere in the row.
        if (!line || apart) {
          line = { x0: p.x0, x1: p.x1, y: p.y, size: p.size, pieces: [p], text: p.text };
          lines.push(line);
          continue;
        }
        if (gap > 0.15 * row.size && !/\s$/.test(line.text) && !/^\s/.test(p.text)) line.text += " ";
        line.text += p.text;
        line.x1 = Math.max(line.x1, p.x1);
        line.pieces.push(p);
        if (p.size > line.size) {
          line.size = p.size;
          line.y = p.y;
        }
      }
    }
    for (const line of lines) {
      const weight = new Map();
      for (const p of line.pieces) weight.set(p.font, (weight.get(p.font) ?? 0) + p.text.length);
      line.font = [...weight].sort((a, b) => b[1] - a[1])[0][0];
      line.styles = weight.size;
    }
    return lines;
  }

  // The lines above and below that belong with the one at (x, y): same size and font, same left edge (the first one may be
  // indented), regular spacing, and no line that ends early before another one starts.
  function paragraphAt(items, x, y, drawn = null, drawnBy = null) {
    const lines = linesOf(items, drawn, drawnBy);
    const hit = lines.find(l => x >= l.x0 - 2 && x <= l.x1 + 2 && y >= l.y - 0.3 * l.size && y <= l.y + l.size);
    if (!hit) return null;
    const alike = (a, b) => a.font === b.font && Math.abs(a.size - b.size) <= 0.05 * Math.max(a.size, b.size);
    const near = (above, below) => {
      const step = above.y - below.y;
      return step > 0.8 * above.size && step <= 1.7 * above.size && above.x0 < below.x1 && below.x0 < above.x1
        && !hasRule(drawn, { x0: Math.max(above.x0, below.x0), x1: Math.min(above.x1, below.x1), y0: below.y + 0.75 * below.size, y1: above.y - 0.05 * above.size }, false);
    };
    const right = lines.filter(l => alike(l, hit) && Math.abs(l.x0 - hit.x0) <= 4 * hit.size).reduce((m, l) => Math.max(m, l.x1), hit.x1);
    // The first word of the next line would have fitted at the end of this one: the line was ended on purpose.
    const endsEarly = (above, below) => {
      const word = below.text.trimStart().split(/\s/)[0];
      const width = (below.x1 - below.x0) * word.length / Math.max(1, below.text.length);
      return above.x1 + width + 0.6 * above.size < Math.min(right, Math.max(above.x1, below.x1, hit.x1));
    };
    const result = [hit];
    let step = 0;
    const steady = s => step === 0 || Math.abs(s - step) <= 0.12 * step;
    for (let current = hit; ;) {
      const next = lines.filter(l => near(current, l) && alike(current, l) && Math.abs(l.x0 - Math.min(...result.map(r => r.x0))) <= 1.5)
        .sort((a, b) => b.y - a.y)[0];
      if (!next || !steady(current.y - next.y) || endsEarly(current, next)) break;
      step ||= current.y - next.y;
      result.push(next);
      current = next;
    }
    for (let current = hit; ;) {
      const previous = lines.filter(l => near(l, current) && alike(l, current)).sort((a, b) => a.y - b.y)[0];
      if (!previous || !steady(previous.y - current.y) || endsEarly(previous, current)) break;
      const aligned = Math.abs(previous.x0 - current.x0) <= 1.5;
      const indented = previous.x0 > current.x0 && previous.x0 - current.x0 <= 4 * current.size;
      if (!aligned && !indented) break;
      step ||= previous.y - current.y;
      result.unshift(previous);
      if (!aligned) break; // the indented line is the first one
      current = previous;
    }
    const text = result.reduce((t, l) => {
      const s = l.text.trim();
      return t === "" ? s : /[^\s-]-$/.test(t) && /^\p{Ll}/u.test(s) ? t + s : t + " " + s;
    }, "");
    return {
      lines: result, text, size: hit.size, font: hit.font, leading: step || 1.2 * hit.size,
      x0: Math.min(...result.map(l => l.x0)), x1: Math.max(...result.map(l => l.x1)), indent: result[0].x0 - Math.min(...result.map(l => l.x0)),
      styles: new Set(result.flatMap(l => l.pieces.map(p => p.font))).size,
    };
  }

  // Which chain draws a piece of text: the one that starts nearest to its left on its baseline (a chain may start with blanks).
  function chainFinder(shows) {
    const heads = new Map();
    for (const s of shows ?? []) if (!heads.has(s.chain)) heads.set(s.chain, s);
    return p => {
      let best = null;
      for (const head of heads.values()) {
        if (head.operator !== "block" && Math.abs(p.y - head.y) <= 0.6 && head.x <= p.x0 + 1.5 && (!best || head.x > best.x)) best = head;
      }
      return best;
    };
  }

  // The commands that draw the paragraph, or a reason: every piece of it must come from a command of the page's own stream, and those
  // commands must draw nothing else. lines: every line of the page.
  function commandsOf(shows, paragraph, lines = paragraph.lines) {
    if (!shows) return { reason: "content" };
    const heads = new Map();
    for (const s of shows) if (!heads.has(s.chain)) heads.set(s.chain, s);
    const pieces = paragraph.lines.flatMap(l => l.pieces.map(p => ({ ...p, left: l.x0 })));
    const chosen = new Set();
    const inBlock = p => shows.some(s => s.operator === "block" && chosen.has(s.chain) && s.lines.some(([x, x1, y]) => Math.abs(p.y - y) <= 0.6 && p.x0 >= x - 1.5 && p.x0 <= x1 + 1.5));
    for (const s of shows) if (s.operator === "block" && s.lines.some(([x, x1, y]) => pieces.some(p => Math.abs(p.y - y) <= 0.6 && p.x0 >= x - 1.5 && p.x0 <= x1 + 1.5))) chosen.add(s.chain);
    const drawnBy = chainFinder(shows);
    for (const p of pieces) {
      if (inBlock(p)) continue;
      const head = drawnBy(p);
      if (!head) return { reason: "notFound" };
      chosen.add(head.chain);
    }
    // Blanks between the pieces, and at their ends.
    for (const [chain, head] of heads) {
      if (head.operator !== "block" && pieces.some(p => Math.abs(p.y - head.y) <= 0.6 && head.x >= p.left - 1.5 && head.x <= p.x1 + 0.5)) chosen.add(chain);
    }
    const own = new Set(paragraph.lines.flatMap(l => l.pieces.map(p => `${p.x0},${p.y}`)));
    for (const p of lines.flatMap(l => l.pieces)) {
      if (own.has(`${p.x0},${p.y}`) || inBlock(p)) continue;
      const head = drawnBy(p);
      if (head && chosen.has(head.chain)) return { reason: "content" };
    }
    const commands = shows.filter(s => chosen.has(s.chain));
    // An edited paragraph goes as a whole: every line of it must be in the paragraph chosen.
    if (commands.some(s => s.operator === "block" && !s.lines.every(([x, , y]) => pieces.some(p => Math.abs(p.y - y) <= 0.6 && Math.abs(p.left - x) <= 4 * p.size)))) return { reason: "content" };
    if (commands.some(s => !isUpright(s.matrix))) return { reason: "rotated" };
    if (commands.some(s => s.render === 3)) return { reason: "scanned" };
    if (commands.some(s => s.render !== 0 && s.render !== 2)) return { reason: "content" };
    return { commands };
  }

  // ---- Drawing: the guard and the colours ----

  const GuardPixels = 4_000_000; // the page is drawn at most this large

  async function draw(page) {
    const base = page.getViewport({ scale: 1, rotation: 0 });
    const scale = Math.min(2, Math.sqrt(GuardPixels / (base.width * base.height)));
    const viewport = page.getViewport({ scale, rotation: 0 });
    const canvas = document.createElement("canvas");
    canvas.width = Math.ceil(viewport.width);
    canvas.height = Math.ceil(viewport.height);
    const context = canvas.getContext("2d", { willReadFrequently: true });
    // Without the annotations: an edit never touches them, and the page may hold some that its document does not (saved since it loaded).
    await page.render({ canvas, canvasContext: context, viewport, background: "#ffffff", annotationMode: lib.AnnotationMode.DISABLE }).promise;
    const image = context.getImageData(0, 0, canvas.width, canvas.height);
    canvas.width = canvas.height = 0;
    return { viewport, width: image.width, height: image.height, data: image.data };
  }
  // A box of user space {x0, y0, x1, y1} in pixels of a drawn page.
  const pixelBox = (drawn, b) => {
    const [ax, ay] = drawn.viewport.convertToViewportPoint(b.x0, b.y1);
    const [bx, by] = drawn.viewport.convertToViewportPoint(b.x1, b.y0);
    return { x0: Math.max(0, Math.floor(ax)), y0: Math.max(0, Math.floor(ay)), x1: Math.min(drawn.width, Math.ceil(bx)), y1: Math.min(drawn.height, Math.ceil(by)) };
  };
  const lineBox = (x0, x1, y, size) => ({ x0: x0 - 0.25 * size, x1: x1 + 0.25 * size, y0: y - 0.35 * size, y1: y + 1.05 * size });
  const contains = (b, x, y) => x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1;

  // The background (most frequent colour) and the text colour (the one furthest from it) of a paragraph.
  function coloursOf(drawn, boxes) {
    const count = new Map();
    for (const b of boxes) {
      for (let y = b.y0; y < b.y1; y++) {
        for (let x = b.x0; x < b.x1; x++) {
          const k = (y * drawn.width + x) * 4;
          const colour = drawn.data[k] << 16 | drawn.data[k + 1] << 8 | drawn.data[k + 2];
          count.set(colour, (count.get(colour) ?? 0) + 1);
        }
      }
    }
    const background = [...count].reduce((a, b) => b[1] > a[1] ? b : a, [0xffffff, 0])[0];
    const distance = c => Math.abs((c >> 16) - (background >> 16)) + Math.abs((c >> 8 & 255) - (background >> 8 & 255)) + Math.abs((c & 255) - (background & 255));
    const text = [...count.keys()].reduce((a, b) => distance(b) > distance(a) ? b : a, background);
    return { background, text };
  }
  // New text outside the old paragraph only covers an empty part of the page: no edge, so no text, rule or border (one colour, or a
  // smooth gradient such as a slide's box), and close to the paragraph's background, so that the text keeps its contrast.
  const BlankStep = 3; // levels between neighbouring pixels
  const BlankDrift = 16; // levels from the paragraph's background
  function isBlank(drawn, box, except, background) {
    const free = (x, y) => !except.some(b => contains(b, x, y));
    const step = (k, n) => Math.max(Math.abs(drawn.data[k] - drawn.data[n]), Math.abs(drawn.data[k + 1] - drawn.data[n + 1]), Math.abs(drawn.data[k + 2] - drawn.data[n + 2]));
    for (let y = box.y0; y < box.y1; y++) {
      for (let x = box.x0; x < box.x1; x++) {
        if (!free(x, y)) continue;
        const k = (y * drawn.width + x) * 4;
        if (Math.abs(drawn.data[k] - (background >> 16)) > BlankDrift || Math.abs(drawn.data[k + 1] - (background >> 8 & 255)) > BlankDrift
          || Math.abs(drawn.data[k + 2] - (background & 255)) > BlankDrift) return false;
        if (x + 1 < box.x1 && free(x + 1, y) && step(k, k + 4) > BlankStep) return false;
        if (y + 1 < box.y1 && free(x, y + 1) && step(k, k + 4 * drawn.width) > BlankStep) return false;
      }
    }
    return true;
  }
  // The pixels that differ outside the given boxes.
  function changedOutside(before, after, boxes) {
    if (before.width !== after.width || before.height !== after.height) return Infinity;
    let changed = 0;
    for (let y = 0, k = 0; y < before.height; y++) {
      for (let x = 0; x < before.width; x++, k += 4) {
        if (Math.abs(before.data[k] - after.data[k]) <= 2 && Math.abs(before.data[k + 1] - after.data[k + 1]) <= 2 && Math.abs(before.data[k + 2] - after.data[k + 2]) <= 2) continue;
        if (!boxes.some(b => contains(b, x, y))) changed++;
      }
    }
    return changed;
  }

  // ---- Fonts: the document's own one when it is installed, otherwise the closest common one ----

  const standard = [[/^(Helvetica|Arial)/i, "Arial"], [/^Times/i, "Times New Roman"], [/^Courier/i, "Courier New"]];
  async function fontFor(baseFont, loadedName) {
    const name = (baseFont ?? "").replace(/^\//, "").replace(/^[A-Z]{6}\+/, "");
    let info = null;
    try {
      info = app.pdfDocument && (await app.pdfDocument.getPage(app.page)).commonObjs.get(loadedName);
    } catch { /* not drawn yet: the name alone decides */ }
    const bold = info?.bold === true || /bold|black|heavy|demi/i.test(name);
    const italic = info?.italic === true || /italic|oblique/i.test(name);
    const tried = /^[\w ,.+()-]{1,100}$/.test(name) ? [...new Set([name, name.replace(",", "-"), name.replace(/[,-]/g, " ")])] : [];
    const loads = async local => {
      try {
        await new FontFace("VersoProbe", `local("${local}")`).load();
        return true;
      } catch {
        return false;
      }
    };
    for (const local of tried) if (await loads(local)) return { local, bold: false, italic: false, substitute: false };
    const family = standard.find(([pattern]) => pattern.test(name))?.[1]
      ?? (info?.fallbackName === "serif" ? "Times New Roman" : info?.fallbackName === "monospace" ? "Courier New" : "Arial");
    const style = `${bold ? " Bold" : ""}${italic ? " Italic" : ""}`;
    const exact = standard.some(([pattern]) => pattern.test(name));
    return { local: await loads(family + style) ? family + style : family, bold: false, italic: false, substitute: !exact };
  }

  // ---- The editor ----

  const sheet = new CSSStyleSheet();
  sheet.replaceSync(`html[data-verso-text="on"] .textLayer{cursor:text}`
    + `html[data-verso-text="on"] .textLayer :is(span,br)::selection{background:transparent}`
    + `.versoTextHover{position:absolute;z-index:4;pointer-events:none;outline:1px dashed Highlight;outline-offset:2px}`
    + `.versoTextEditor{position:absolute;z-index:5;margin:0;padding:0;border:0;outline:2px solid Highlight;outline-offset:3px;`
    + `white-space:pre-wrap;overflow-wrap:break-word;text-align:start;direction:ltr;font-kerning:auto;font-synthesis:none;cursor:text;user-select:text}`
    + `.versoTextEditor[data-fits="no"]{outline-color:#d13438}`);
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

  let on = false;
  let seq = 0;
  let faces = 0;
  let picked = null; // the paragraph being edited
  let swallowClick = false; // the click of a pointerdown that applied a change
  let payload = null; // bytes waiting for the host's buffer
  let checking = null; // what verify compares
  let hover = null;
  let hovers = 0;

  const pageAt = target => target instanceof Element ? target.closest("#viewer .page[data-page-number]") : null;
  const pointIn = (pageDiv, e) => {
    const number = Number(pageDiv.dataset.pageNumber);
    const view = app.pdfViewer.getPageView(number - 1);
    const rect = pageDiv.getBoundingClientRect();
    const [x, y] = view.viewport.convertToPdfPoint(e.clientX - rect.left - pageDiv.clientLeft, e.clientY - rect.top - pageDiv.clientTop);
    return { number, view, x, y };
  };
  // The pages drawn last, as they are before an edit: finding paragraphs, colours, free space and the guard all read them.
  const drawings = new Map();
  const drawingOf = number => {
    let drawing = drawings.get(number);
    if (!drawing) {
      if (drawings.size >= 2) drawings.delete(drawings.keys().next().value); // up to 16 MB each
      drawing = app.pdfDocument.getPage(number).then(draw);
      drawings.set(number, drawing);
      drawing.catch(() => drawings.delete(number));
    }
    return drawing;
  };
  const contents = new Map(); // page number -> text items
  const itemsOf = async number => {
    let items = contents.get(number);
    if (!items) {
      items = (await (await app.pdfDocument.getPage(number)).getTextContent()).items;
      contents.set(number, items);
    }
    return items;
  };
  const place = (element, view, b) => {
    const [ax, ay] = view.viewport.convertToViewportPoint(b.x0, b.y1);
    const [bx, by] = view.viewport.convertToViewportPoint(b.x1, b.y0);
    Object.assign(element.style, { left: `${ax}px`, top: `${ay}px`, width: `${bx - ax}px`, height: `${by - ay}px` });
  };
  const boxOf = p => ({ x0: p.x0, x1: p.x1, y0: p.lines[p.lines.length - 1].y - 0.25 * p.size, y1: p.lines[0].y + 0.9 * p.size });

  // An applied edit reloads the page: the user finds the same place at the same zoom (this tab's own session storage, InPrivate).
  // The place is one within the edited page: pdf.js gives every page the size of the first one until it has read them all, so
  // the place is set at once, and again then.
  const ViewKey = "versoTextView";
  const topOf = number => app.pdfViewer.getPageView(number - 1).div.getBoundingClientRect().top - app.pdfViewer.container.getBoundingClientRect().top;
  const keepView = number =>
    sessionStorage.setItem(ViewKey, JSON.stringify({ scale: app.pdfViewer.currentScaleValue, number, top: topOf(number), left: app.pdfViewer.container.scrollLeft }));
  const restoreView = () => {
    const kept = sessionStorage.getItem(ViewKey);
    sessionStorage.removeItem(ViewKey);
    if (!kept) return;
    const { scale, number, top, left } = JSON.parse(kept);
    const viewer = app.pdfViewer;
    const { container } = viewer;
    viewer.currentScaleValue = scale;
    viewer.currentPageNumber = number;
    let moved = false; // the user's own scrolling wins
    const byUser = () => { moved = true; };
    for (const type of ["wheel", "pointerdown", "keydown"]) window.addEventListener(type, byUser, { capture: true, once: true });
    const place = () => {
      if (!moved) container.scrollTo(left, container.scrollTop + topOf(number) - top);
    };
    place();
    viewer.pagesPromise?.then(() => requestAnimationFrame(place));
  };

  function setMode(value) {
    if (on === value) return;
    on = value;
    if (on) {
      restoreView();
      document.documentElement.dataset.versoText = "on";
      // The clicks on the page are the editor's now: an annotation tool left on would only look chosen (internal 25).
      app.eventBus.dispatch("switchannotationeditormode", { source: window, mode: lib.AnnotationEditorType.NONE });
    }
    else {
      delete document.documentElement.dataset.versoText;
      close();
    }
    hover?.remove();
    hover = null;
  }

  function close() {
    if (!picked) return;
    picked.editor?.remove();
    if (picked.face) document.fonts.delete(picked.face);
    picked = null;
    payload = null;
    checking = null;
    post({ type: "textState", editing: false, changed: false });
  }
  const refuse = reason => {
    const was = picked !== null;
    close();
    post({ type: "textRefused", reason });
    return was;
  };

  document.addEventListener("pointermove", async e => {
    if (!on || picked) return;
    const pageDiv = pageAt(e.target);
    if (!pageDiv) return;
    const { number, view, x, y } = pointIn(pageDiv, e);
    const turn = ++hovers;
    const p = view.viewport.rotation === 0 ? paragraphAt(await itemsOf(number), x, y, await drawingOf(number).catch(() => null)) : null;
    if (!on || picked || turn !== hovers) return; // a later move has its own answer
    if (!p) {
      hover?.remove();
      hover = null;
      return;
    }
    if (!hover) {
      hover = document.createElement("div");
      hover.className = "versoTextHover";
    }
    if (hover.parentElement !== pageDiv) pageDiv.append(hover);
    place(hover, view, boxOf(p));
  }, true);

  // A click chooses a paragraph; with an editor open, a click outside it applies the change. In the pages panel too: the page reloads
  // with the text, which would undo what the click had selected, so this click does nothing else.
  window.addEventListener("click", e => {
    if (!swallowClick) return;
    swallowClick = false;
    e.preventDefault();
    e.stopImmediatePropagation();
  }, true);
  window.addEventListener("pointerdown", e => {
    swallowClick = false;
    if (!on || e.button !== 0) return;
    if (picked?.editor?.contains(e.target)) return;
    if (picked?.editor && e.target instanceof Element && e.target.closest("#viewsManager")) {
      if (!picked.changed) {
        close();
        return;
      }
      swallowClick = true;
      e.preventDefault();
      e.stopImmediatePropagation();
      apply();
      return;
    }
    const pageDiv = pageAt(e.target);
    if (!pageDiv) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    if (picked) {
      if (picked.editor) apply();
      return;
    }
    const { number, view, x, y } = pointIn(pageDiv, e);
    pick(number, view, x, y);
  }, true);

  // The rest of the click does nothing on the page: a link would be followed (pdf.js then shows another page and gives it the keyboard,
  // at times once the editor is open), a form field would take the keyboard.
  for (const type of ["mousedown", "mouseup", "click", "dblclick"]) {
    window.addEventListener(type, e => {
      if (!on || e.button !== 0 || !pageAt(e.target) || picked?.editor?.contains(e.target)) return;
      e.preventDefault();
      e.stopImmediatePropagation();
    }, true);
  }

  async function pick(number, view, x, y) {
    if (view.viewport.rotation !== 0) {
      refuse("rotated");
      return;
    }
    const current = picked = { seq: ++seq, number, view };
    hover?.remove();
    hover = null;
    const items = await itemsOf(number);
    const drawn = await drawingOf(number).catch(() => null);
    if (picked !== current) return;
    if (!drawn) {
      refuse("content");
      return;
    }
    current.before = drawn;
    const paragraph = paragraphAt(items, x, y, drawn);
    if (!paragraph) {
      refuse(items.some(t => turnedAt(t, x, y)) ? "rotated" : "noText");
      return;
    }
    current.point = [x, y];
    post({ type: "textPick", seq: current.seq, page: number });
  }

  // The host's answer: the page's content stream at url, and the names of its fonts.
  async function open(m) {
    const current = picked;
    if (!current || current.seq !== m.seq || current.editor) return;
    if (!m.url) {
      refuse(typeof m.reason === "string" ? m.reason : "content");
      return;
    }
    try {
      const response = await fetch(m.url);
      if (!response.ok) throw new Error("content");
      current.stream = new Uint8Array(await response.arrayBuffer());
      const shows = scan(current.stream);
      const items = await itemsOf(current.number);
      const drawnBy = chainFinder(shows);
      const lines = linesOf(items, current.before, drawnBy);
      current.paragraph = paragraphAt(items, ...current.point, current.before, drawnBy);
      const found = current.paragraph ? commandsOf(shows, current.paragraph, lines) : { reason: "noText" };
      if (picked !== current) return;
      if (found.reason) {
        refuse(found.reason);
        return;
      }
      current.commands = found.commands;
      const p = current.paragraph;
      current.old = p.lines.map(l => pixelBox(current.before, lineBox(l.x0, l.x1, l.y, l.size)));
      current.colours = coloursOf(current.before, current.old);
      const fill = found.commands[0].fill;
      const hex = c => "#" + c.toString(16).padStart(6, "0");
      current.colour = fill ? hex(fill.reduce((n, c) => n << 8 | Math.round(255 * Math.min(1, Math.max(0, c))), 0)) : hex(current.colours.text);
      const edited = found.commands.find(s => s.operator === "block");
      current.font = edited ? { local: edited.local, bold: edited.bold, italic: false, substitute: false } : await fontFor(m.fonts?.[found.commands[0].font], p.font);
      if (!edited) current.font.bold ||= found.commands.every(s => s.render === 2); // filled and outlined: how Word writes a bold it has no font for
      current.family = "VersoEdit" + ++faces;
      current.face = new FontFace(current.family, `local("${current.font.local}")`);
      await current.face.load();
      if (picked !== current) return;
      document.fonts.add(current.face);
      current.limit = rightLimit(lines, p, current.view.pdfPage.view);
      show(current);
    } catch {
      if (picked === current) refuse("content");
    }
  }

  // How far a line may go: a one-line paragraph up to the next text on its row, or the right edge of the page's text or a margin as wide
  // as the left one (a title can be the widest text of its page); a longer one hardly more than its longest line (its letters and
  // spaces may have been tightened to fit). Whatever the limit, text goes on only over empty background.
  function rightLimit(lines, p, [pageLeft, , pageRight]) {
    const slack = Math.max(0.5, 0.02 * (p.x1 - p.x0));
    if (p.lines.length > 1) return p.x1 + slack;
    const beside = lines.filter(l => l.x0 > p.x1 && Math.abs(l.y - p.lines[0].y) < p.size).map(l => l.x0 - 0.5 * p.size);
    const margin = pageRight - (Math.min(...lines.map(l => l.x0)) - pageLeft);
    return Math.max(p.x1 + slack, Math.min(...beside, Math.max(margin, ...lines.map(l => l.x1))));
  }

  function show(current) {
    const p = current.paragraph;
    const editor = current.editor = document.createElement("div");
    editor.className = "versoTextEditor";
    editor.contentEditable = "plaintext-only";
    editor.spellcheck = false;
    editor.textContent = current.initial = p.text;
    Object.assign(editor.style, {
      fontFamily: current.family, color: current.colour,
      fontWeight: current.font.bold ? "bold" : "normal", fontSynthesis: current.font.bold ? "weight" : "none",
      backgroundColor: "#" + current.colours.background.toString(16).padStart(6, "0"),
    });
    // In the scrolled container, not in the page: pdf.js empties a page's element when it draws it again (zoom, scrolling far).
    app.pdfViewer.container.append(editor);
    // Where the first baseline falls in the editor, per pixel of font size, for each size tried: measured, since fonts place theirs
    // differently in a line.
    const probe = document.createElement("span");
    probe.style.cssText = "display:inline-block;width:0;height:0;vertical-align:baseline";
    editor.prepend(probe);
    current.baselines = new Map(Shrinks.map(shrink => {
      editor.style.fontSize = `${100 * shrink}px`;
      editor.style.lineHeight = `${100 * p.leading / p.size}px`;
      return [shrink, (probe.getBoundingClientRect().bottom - editor.getBoundingClientRect().top) / 100 * p.size];
    }));
    probe.remove();
    current.shrink = 1;
    arrange(current);
    for (const type of ["keydown", "keyup", "keypress", "beforeinput", "input", "paste", "copy", "cut", "pointerup", "dblclick", "contextmenu", "drop", "dragover"])
      editor.addEventListener(type, e => e.stopPropagation());
    editor.addEventListener("drop", e => e.preventDefault());
    editor.addEventListener("keydown", e => {
      if (e.key === "Escape") {
        e.preventDefault();
        close();
      } else if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) {
        e.preventDefault();
        apply();
      }
    });
    editor.addEventListener("input", () => {
      fit(current);
      const changed = textOf(editor) !== current.initial;
      if (changed !== current.changed) {
        current.changed = changed;
        post({ type: "textState", editing: true, changed });
      }
    });
    current.changed = false;
    fit(current);
    editor.focus();
    const range = document.createRange();
    range.selectNodeContents(editor);
    range.collapse(false);
    getSelection().removeAllRanges();
    getSelection().addRange(range);
    post({ type: "textState", editing: true, changed: false });
    if (current.font.substitute) post({ type: "textRefused", reason: "font" });
  }

  // A text slightly too long is drawn slightly smaller, down to 90 %; beyond that it does not fit.
  const Shrinks = [1, 0.98, 0.96, 0.94, 0.92, 0.9];
  const baselineOf = current => current.baselines.get(current.shrink);

  // Size and place of the editor over its paragraph, at the current zoom.
  function arrange(current) {
    const { editor, view, paragraph: p } = current;
    const scale = view.viewport.scale;
    const container = app.pdfViewer.container;
    const page = view.div.getBoundingClientRect();
    const outer = container.getBoundingClientRect();
    const [x, y] = view.viewport.convertToViewportPoint(p.x0, p.lines[0].y);
    Object.assign(editor.style, {
      fontSize: `${p.size * current.shrink * scale}px`, lineHeight: `${p.leading * scale}px`, textIndent: `${p.indent * scale}px`,
      width: `${(current.limit - p.x0) * scale + 1}px`,
      left: `${page.left + view.div.clientLeft + x - outer.left - container.clientLeft + container.scrollLeft}px`,
      // The baseline in a line of fixed height moves with the font's size by half the difference of its ascent and descent.
      top: `${page.top + view.div.clientTop + y - baselineOf(current) * scale - outer.top - container.clientTop + container.scrollTop}px`,
    });
  }
  app.eventBus.on("scalechanging", () => requestAnimationFrame(() => { if (picked?.editor) arrange(picked); }));
  window.addEventListener("resize", () => requestAnimationFrame(() => { if (picked?.editor) arrange(picked); }));
  // Pages shown one at a time: leaving the page ends its edit.
  app.eventBus.on("pagechanging", e => {
    if (!picked?.editor || app.pdfViewer.scrollMode !== 3 || e.pageNumber === picked.number) return;
    if (picked.changed) apply();
    else close();
  });

  const textOf = editor => editor.innerText.replace(/ /g, " ").replace(/\n$/, "");

  // The lines as Chromium wraps them, in user space.
  function layout(current) {
    const { editor, view, paragraph: p } = current;
    const scale = view.viewport.scale;
    const origin = editor.getBoundingClientRect();
    const rows = [];
    const walker = document.createTreeWalker(editor, NodeFilter.SHOW_TEXT);
    const range = document.createRange();
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const value = node.nodeValue;
      for (let k = 0; k < value.length;) {
        const n = value.codePointAt(k) > 0xffff ? 2 : 1;
        range.setStart(node, k);
        range.setEnd(node, k + n);
        const character = value.substring(k, k + n);
        k += n;
        if (character === "\n") continue;
        const rect = range.getClientRects()[0];
        if (!rect) continue;
        const index = Math.round((rect.top - origin.top) / (p.leading * scale));
        let row = rows.find(r => r.index === index);
        if (!row) rows.push(row = { index, text: "", left: rect.left - origin.left, right: 0 });
        row.text += character;
        if (character.trim()) row.right = rect.right - origin.left;
      }
    }
    return rows.filter(r => r.text.trim()).sort((a, b) => a.index - b.index)
      .map(r => ({ text: r.text.trimEnd(), x: p.x0 + r.left / scale, x1: p.x0 + r.right / scale, y: p.lines[0].y - r.index * p.leading }));
  }

  // Does the new text fit: inside the paragraph, or over an empty part of the page? Shown by the colour of the outline.
  function fit(current) {
    let lines = null;
    for (const shrink of Shrinks) {
      if (shrink !== current.shrink) {
        current.shrink = shrink;
        arrange(current);
      }
      lines = fitAt(current);
      if (lines) break;
    }
    if (!lines) {
      current.shrink = 1;
      arrange(current);
    }
    current.editor.dataset.fits = lines ? "yes" : "no";
    return lines;
  }

  function fitAt(current) {
    const lines = layout(current);
    const [, , , top] = current.view.pdfPage.view;
    const bottom = current.view.pdfPage.view[1];
    const boxes = lines.map(l => pixelBox(current.before, { x0: l.x, x1: l.x1, y0: l.y - 0.28 * current.paragraph.size, y1: l.y + 0.8 * current.paragraph.size }));
    const fits = lines.every(l => l.y - 0.3 * current.paragraph.size > bottom && l.y < top)
      && boxes.every(b => isBlank(current.before, b, current.old, current.colours.background));
    return fits ? lines : null;
  }

  function apply() {
    const current = picked;
    if (!current?.editor || payload) return;
    if (!current.changed) {
      close();
      return;
    }
    const lines = fit(current);
    if (!lines) {
      post({ type: "textRefused", reason: "space" }); // the editor stays open: the text can be shortened
      return;
    }
    const [x0, y0, x1, y1] = current.view.pdfPage.view;
    const model = JSON.stringify({
      page: current.number, box: [x0, y0, x1, y1], font: current.font.local, bold: current.font.bold, size: current.paragraph.size * current.shrink, colour: current.colour,
      lines: lines.map(l => ({ x: l.x, x1: l.x1, y: l.y, text: l.text })),
    });
    const head = new TextEncoder().encode(model);
    const stream = withoutShows(current.stream, current.commands);
    payload = new Uint8Array(4 + head.length + stream.length);
    new DataView(payload.buffer).setInt32(0, head.length, true);
    payload.set(head, 4);
    payload.set(stream, 4 + head.length);
    current.editor.contentEditable = "false";
    checking = {
      seq: current.seq, number: current.number, before: current.before, lines,
      boxes: [...current.old, ...lines.map(l => pixelBox(current.before, lineBox(l.x, l.x1, l.y, current.paragraph.size)))],
    };
    post({ type: "textApply", seq: current.seq, size: payload.length });
  }

  // The host wrote a candidate, not kept yet: the page is drawn again, and only the paragraph may differ.
  async function verify(m) {
    const c = checking;
    if (!c || c.seq !== m.seq || typeof m.url !== "string") return;
    let reason = "guard";
    const tasks = [];
    const open = async url => {
      const task = lib.getDocument({ ...window.PDFViewerApplicationOptions.getAll(4 /* OptionKind.API */), url });
      tasks.push(task);
      return task.promise;
    };
    try {
      const doc = await open(m.url);
      const page = await doc.getPage(c.number);
      const after = await draw(page);
      let changed = doc.numPages === app.pdfDocument.numPages ? changedOutside(c.before, after, c.boxes) : Infinity;
      // Two copies of one document can be drawn a few levels apart, all over a page: measured with Acrobat's PDFs, where it depends on
      // the page each copy drew first (the viewer began elsewhere). So the document before the edit is then drawn as the candidate was,
      // in a copy of its own, and the comparison is as strict.
      if (changed > 0 && Number.isFinite(changed)) {
        const base = await open(new URLSearchParams(location.search).get("file"));
        changed = changedOutside(await draw(await base.getPage(c.number)), after, c.boxes);
      }
      const squeeze = s => s.normalize("NFKC").replace(/\s/g, "");
      const text = squeeze((await page.getTextContent()).items.map(t => t.str ?? "").join(""));
      if (changed === 0 && c.lines.every(l => text.includes(squeeze(l.text)))) reason = "none";
    } catch { /* not readable: refused */ } finally {
      for (const task of tasks) task.destroy();
    }
    if (checking !== c) return;
    if (reason === "none") keepView(c.number);
    post({ type: "textVerified", seq: c.seq, ok: reason === "none" });
    if (reason !== "none") {
      resume();
    }
  }

  // An edit that was not kept: the editor takes the keyboard again, with the text as typed.
  function resume() {
    payload = null;
    checking = null;
    if (!picked?.editor) return;
    picked.editor.contentEditable = "plaintext-only";
    picked.editor.focus();
  }

  webview.addEventListener("message", e => {
    const m = e.data;
    if (!m || m.v !== 1) return;
    if (m.type === "textMode") setMode(m.on === true);
    else if (m.type === "textContent") open(m);
    else if (m.type === "textVerify") verify(m);
    else if (m.type === "textCommit") {
      if (picked?.editor && picked.changed) apply();
      else close();
    } else if (m.type === "textCancel") close();
    else if (m.type === "textFailed") resume();
  });
  webview.addEventListener("sharedbufferreceived", e => {
    const data = e.additionalData;
    if (data?.kind !== "textEdit") return;
    const buffer = e.getBuffer();
    const ok = payload && picked && data.seq === picked.seq && buffer.byteLength === payload.length;
    if (ok) new Uint8Array(buffer).set(payload);
    webview.releaseBuffer(buffer);
    if (ok) post({ type: "textWritten", seq: picked.seq });
  });

  // For the tests: the pure parts.
  window.versoTextEdit = Object.freeze({ scan, withoutShows, linesOf, paragraphAt, commandsOf, draw });
})();
