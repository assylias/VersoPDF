using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VersoPdf.Bridge;

public abstract record BridgeMessage;
public sealed record ReadyMessage(string PdfjsVersion) : BridgeMessage;
public sealed record LoadedMessage(int NumPages, string Fingerprint) : BridgeMessage;
public sealed record LoadFailedMessage(string Reason) : BridgeMessage;
public sealed record ModifiedMessage(int Seq) : BridgeMessage;
public sealed record SaveReadyMessage(int RequestId, int Size) : BridgeMessage;
public sealed record SaveWrittenMessage(int RequestId) : BridgeMessage;
public sealed record SaveFailedMessage(int RequestId, string Reason) : BridgeMessage;
// Value: int for numeric preferences, string for colours and zoom presets (F11).
public sealed record PrefMessage(string Name, object Value) : BridgeMessage;
public sealed record LastPageMessage(int Page) : BridgeMessage;
// Answer to the host's checkModified {seq}: every change was reported before it (messages are ordered).
public sealed record CheckedMessage(int Seq) : BridgeMessage;
// Answer to the host's insertSignature {requestId} (F7).
public sealed record SignatureInsertedMessage(int RequestId, bool Ok) : BridgeMessage;
// Files dropped on the page (F12): no data at all; the files are the CoreWebView2File objects attached by WebView2 (DroppedFiles).
public sealed record FilesDroppedMessage : BridgeMessage;
// F21: the page organiser.
public sealed record PagesStateMessage(bool Altered, int Count) : BridgeMessage;
// Level: full | select | none; Reason: none | checking | annotated | unsaved (allowed pairs only).
public sealed record PagesToolsMessage(string Level, string Reason) : BridgeMessage;
public sealed record PagesBlockedMessage(string Reason) : BridgeMessage;
public sealed record PagesGuardMessage(string Reason) : BridgeMessage;
public sealed record AnnotateBlockedMessage : BridgeMessage;

// F21: a click refused for changes not saved; action: what waits for the save (pages: a page gesture; annotate: a tool).
public sealed record SaveFirstMessage(string Action) : BridgeMessage;
public sealed record InsertRequestMessage(int After) : BridgeMessage;
// F21: a right click on a thumbnail, where it was (device pixels in the view): the window shows its pages menu.
public sealed record PagesMenuMessage(int X, int Y) : BridgeMessage;
// F21: a click, the wheel or Esc in the page: the pages menu closes.
public sealed record PagesMenuDismissMessage : BridgeMessage;
public sealed record ExportRequestMessage(int Count) : BridgeMessage;
// Turns: quarter turns clockwise of the Count selected pages, 1 (right) or 3 (left).
public sealed record RotateRequestMessage(int Count, int Turns) : BridgeMessage;
// F25: opens the host's "Combine files" dialog.
public sealed record CombineRequestMessage : BridgeMessage;
// F26: opens the host's password dialog.
public sealed record PasswordRequestMessage : BridgeMessage;
// F27: starts the text recognition. Then, for each page the host asks for (ocrPage), its picture: grey, one byte per pixel, in a shared buffer.
public sealed record OcrRequestMessage : BridgeMessage;
public sealed record OcrPageReadyMessage(int RequestId, int Width, int Height) : BridgeMessage;
public sealed record OcrPageWrittenMessage(int RequestId) : BridgeMessage;
// Reason: hasText (nothing to read), unsaved (changes the saved version does not have), failed.
public sealed record OcrPageFailedMessage(int RequestId, string Reason) : BridgeMessage;
public sealed record PageOrderReadyMessage(int RequestId, int Count) : BridgeMessage;
public sealed record PageOrderWrittenMessage(int RequestId) : BridgeMessage;
public sealed record PageOrderFailedMessage(int RequestId, string Reason) : BridgeMessage;
// Answer to the host's pagesPolicy {seq, ...}: the page applies it (F21).
public sealed record PagesPolicyAppliedMessage(int Seq) : BridgeMessage;

// F24: text editing. The page chose a paragraph of a page (its content stream is asked for); the editor's state; a refusal
// (the host words it); an edit of Size bytes ready for the host's buffer, then written to it; the page drawn before and after.
public sealed record TextModeRequestMessage : BridgeMessage;
public sealed record TextPickMessage(int Seq, int Page) : BridgeMessage;
public sealed record TextStateMessage(bool Editing, bool Changed) : BridgeMessage;
public sealed record TextRefusedMessage(string Reason) : BridgeMessage;
public sealed record TextApplyMessage(int Seq, int Size) : BridgeMessage;
public sealed record TextWrittenMessage(int Seq) : BridgeMessage;
public sealed record TextVerifiedMessage(int Seq, bool Ok) : BridgeMessage;
// F28: starts the marking; then the areas marked on a page (0: none any more), and a print refused meanwhile. For each page the host asks for
// (redactPage), its picture: grey or rgb, one byte per value, or a jpeg; Scale: millionths of a pixel a point. At last what the page read in
// the copy (redactCheck): redactFound for each page that still says what was blacked out, then redactChecked.
public sealed record RedactRequestMessage : BridgeMessage;
public sealed record RedactMarksMessage(int Page, int Count) : BridgeMessage;
public sealed record RedactPrintMessage : BridgeMessage;
public sealed record RedactPageReadyMessage(int RequestId, int Width, int Height, int Scale, string Format, int Size) : BridgeMessage;
public sealed record RedactPageWrittenMessage(int RequestId) : BridgeMessage;
public sealed record RedactPageFailedMessage(int RequestId) : BridgeMessage;
public sealed record RedactFoundMessage(int RequestId, int Page) : BridgeMessage;
public sealed record RedactCheckedMessage(int RequestId, bool Ok, bool InName) : BridgeMessage;

// F29: what the page shows, for the ribbon (it decides nothing). Zoom in percent; Fit: a zoom preset or custom; Scroll, Spread and Side: pdf.js's numbers
// (Side 0: closed); Views: a bit for each other view of the side panel the document has (1 outline, 2 attachments, 4 layers); Ticked: the pages
// ticked in the panel, TickedPage the first one (0: none); Selected: an annotation is; Paste: pages were cut or copied.
public sealed record ViewStateMessage(int Page, int Pages, int Zoom, string Fit, string Tool, bool Hand, int Scroll, int Spread, int Side, int Views, int Ticked, int TickedPage,
    bool Undo, bool Redo, bool Selected, bool Paste) : BridgeMessage;

public sealed record BridgeResult(bool Accepted, BridgeMessage? Message, string? Error)
{
    public static BridgeResult Accept(BridgeMessage m) => new(true, m, null);
    public static BridgeResult Reject(string error) => new(false, null, error);
}

// Validates page -> host messages of one tab against the closed list of message types. Never throws for any input string.
public sealed class BridgeValidator(string origin)
{
    public const int MaxMessageBytes = 4096;
    public const string PdfjsVersion = "6.5.438";
    public const int MaxPages = 100_000;
    // A point in the view, device pixels (Win32 coordinates).
    public const int MaxPoint = 32_767;
    // F27: the picture of a page. An A4 page at 300 dpi is 8.7 million pixels.
    public const int MaxOcrSide = 10_000, MaxOcrPixels = 25_000_000;
    public const int MinSaveSize = 8, MaxSaveSize = 1 << 30;
    static readonly string[] s_loadFailedReasons = ["invalid", "password", "unexpected"];
    static readonly string[] s_saveFailedReasons = ["noDocument", "pdfjsError", "tooLarge"];
    static readonly (string Level, string Reason)[] s_pagesTools = [("full", "none"), ("select", "annotated"), ("none", "checking"), ("none", "unsaved"), ("none", "password")];
    static readonly string[] s_pagesBlockedReasons = ["checking", "annotated", "unsaved", "password"];
    static readonly string[] s_pagesGuardReasons = ["signed"];
    static readonly string[] s_pageOrderFailedReasons = ["notAltered", "annotations", "noSelection", "pdfjsError"];
    static readonly string[] s_textRefusedReasons = ["noText", "rotated", "scanned", "notFound", "content", "space", "font", "busy", "unsaved"];
    public const int MaxTextEditSize = 64 << 20;
    // F28: the picture of a page. An A4 page at 300 dpi is 8.7 million pixels; a slide 50 cm wide would be 20, sharper than any screen and 100 MB drawn.
    public const int MaxRedactSide = 10_000, MaxRedactPixels = 12_000_000, MaxRedactScale = 5_000_000, MaxMarks = 10_000;
    public static readonly string[] ZoomPresets = ["auto", "page-actual", "page-fit", "page-width"];
    static readonly string[] s_tools = ["none", "highlight", "comment", "text", "draw", "image"];
    static readonly JsonDocumentOptions s_options = new() { MaxDepth = 4 };

    // Preferences: integer ranges, or colours (#rrggbb), or zoom (preset or 10..1000 %).
    static readonly Dictionary<string, (int Min, int Max)> s_intPrefs = new(StringComparer.Ordinal)
    {
        ["scrollMode"] = (0, 3), ["spreadMode"] = (0, 2), ["sidebarView"] = (0, 4), ["freeTextSize"] = (5, 100), ["inkThickness"] = (1, 20),
    };
    static readonly string[] s_colorPrefs = ["freeTextColor", "inkColor", "highlightColor"];

    enum Phase { None, Requested, Ready }

    enum TextPhase { None, Picked, Applying, Written }

    readonly string _viewer = origin + "/pdfjs/web/viewer.html";
    bool _ready;
    bool _loaded;
    int _lastSeq;
    int _requestId;
    Phase _phase;
    // Current page count: loaded, then each pagesState (F21: insertRequest, exportRequest and rotateRequest are bounded by it).
    int _count;
    // F24: one edit at a time, its steps in order.
    int _textSeq;
    TextPhase _textPhase;

    public int ParseCount { get; private set; }
    public bool VersionMismatch { get; private set; }

    // The host has just sent saveRequest {requestId}: only that request may now be answered, in order, once.
    public void BeginRequest(int requestId)
    {
        _requestId = requestId;
        _phase = Phase.Requested;
    }

    // The host gave up on the request (timeout): late answers are refused.
    public void EndRequest()
    {
        _requestId = 0;
        _phase = Phase.None;
    }

    // F24: the host gave up on the edit being applied; the page may apply it again.
    public void EndTextEdit()
    {
        if (_textPhase != TextPhase.None) _textPhase = TextPhase.Picked;
    }

    public BridgeResult Validate(string? json, string? source)
    {
        if (json is null || Encoding.UTF8.GetByteCount(json) > MaxMessageBytes) return BridgeResult.Reject("size");
        if (!IsOwnViewer(source)) return BridgeResult.Reject("source");
        BridgeMessage? message;
        try
        {
            ParseCount++;
            using var doc = JsonDocument.Parse(json, s_options);
            message = Read(doc.RootElement);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return BridgeResult.Reject("json");
        }
        return message switch
        {
            null => BridgeResult.Reject("schema"),
            ReadyMessage when _ready => BridgeResult.Reject("duplicate ready"),
            ReadyMessage r when r.PdfjsVersion != PdfjsVersion => Mismatch(),
            ReadyMessage r => Mark(() => _ready = true, r),
            _ when !_ready => BridgeResult.Reject("before ready"),
            LoadedMessage when _loaded => BridgeResult.Reject("duplicate loaded"),
            LoadedMessage l => Mark(() =>
            {
                _loaded = true;
                _count = l.NumPages;
            }, l),
            LastPageMessage or CheckedMessage or ViewStateMessage when !_loaded => BridgeResult.Reject("before loaded"),
            PagesStateMessage or PagesToolsMessage or PagesBlockedMessage or PagesGuardMessage or AnnotateBlockedMessage or SaveFirstMessage or PagesMenuMessage
                or PagesMenuDismissMessage or InsertRequestMessage or ExportRequestMessage or RotateRequestMessage or CombineRequestMessage or PasswordRequestMessage or OcrRequestMessage or PagesPolicyAppliedMessage when !_loaded => BridgeResult.Reject("before loaded"),
            TextModeRequestMessage or TextPickMessage or TextStateMessage or TextRefusedMessage or TextApplyMessage or TextWrittenMessage or TextVerifiedMessage when !_loaded
                => BridgeResult.Reject("before loaded"),
            TextPickMessage t when t.Seq <= _textSeq || t.Page > _count => BridgeResult.Reject("text"),
            TextPickMessage t => Mark(() =>
            {
                _textSeq = t.Seq;
                _textPhase = TextPhase.Picked;
            }, t),
            TextApplyMessage t when t.Seq != _textSeq || _textPhase != TextPhase.Picked => BridgeResult.Reject("text"),
            TextApplyMessage t => Mark(() => _textPhase = TextPhase.Applying, t),
            TextWrittenMessage t when t.Seq != _textSeq || _textPhase != TextPhase.Applying => BridgeResult.Reject("text"),
            TextWrittenMessage t => Mark(() => _textPhase = TextPhase.Written, t),
            TextVerifiedMessage t when t.Seq != _textSeq || _textPhase != TextPhase.Written => BridgeResult.Reject("text"),
            TextVerifiedMessage t => Mark(() => _textPhase = TextPhase.Picked, t),
            RedactRequestMessage or RedactMarksMessage or RedactPrintMessage when !_loaded => BridgeResult.Reject("before loaded"),
            RedactMarksMessage m when m.Page > _count => BridgeResult.Reject("page"),
            RedactPageReadyMessage p when p.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            RedactPageReadyMessage p => Mark(() => _phase = Phase.Ready, p),
            RedactPageWrittenMessage w when w.RequestId != _requestId || _phase != Phase.Ready => BridgeResult.Reject("request"),
            RedactPageFailedMessage f when f.RequestId != _requestId || _phase == Phase.None => BridgeResult.Reject("request"),
            RedactFoundMessage f when f.RequestId != _requestId || _phase != Phase.Requested || f.Page > _count => BridgeResult.Reject("request"),
            RedactCheckedMessage c when c.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            RedactPageWrittenMessage or RedactPageFailedMessage or RedactCheckedMessage => Mark(() =>
            {
                _phase = Phase.None;
                _requestId = 0;
            }, message),
            PagesStateMessage s => Mark(() => _count = s.Count, s),
            InsertRequestMessage i when i.After > _count => BridgeResult.Reject("after"),
            ExportRequestMessage x when x.Count > _count => BridgeResult.Reject("count"),
            RotateRequestMessage t when t.Count > _count => BridgeResult.Reject("count"),
            PageOrderReadyMessage p when p.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            PageOrderReadyMessage p => Mark(() => _phase = Phase.Ready, p),
            PageOrderWrittenMessage w when w.RequestId != _requestId || _phase != Phase.Ready => BridgeResult.Reject("request"),
            PageOrderFailedMessage f when f.RequestId != _requestId || _phase == Phase.None => BridgeResult.Reject("request"),
            PageOrderWrittenMessage or PageOrderFailedMessage => Mark(() =>
            {
                _phase = Phase.None;
                _requestId = 0;
            }, message),
            OcrPageReadyMessage p when p.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            OcrPageReadyMessage p => Mark(() => _phase = Phase.Ready, p),
            OcrPageWrittenMessage w when w.RequestId != _requestId || _phase != Phase.Ready => BridgeResult.Reject("request"),
            OcrPageFailedMessage f when f.RequestId != _requestId || _phase == Phase.None => BridgeResult.Reject("request"),
            OcrPageWrittenMessage or OcrPageFailedMessage => Mark(() =>
            {
                _phase = Phase.None;
                _requestId = 0;
            }, message),
            ModifiedMessage m when m.Seq <= _lastSeq => BridgeResult.Reject("seq"),
            ModifiedMessage m => Mark(() => _lastSeq = m.Seq, m),
            SaveReadyMessage s when s.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            SaveReadyMessage s => Mark(() => _phase = Phase.Ready, s),
            SaveWrittenMessage w when w.RequestId != _requestId || _phase != Phase.Ready => BridgeResult.Reject("request"),
            SaveFailedMessage f when f.RequestId != _requestId || _phase == Phase.None => BridgeResult.Reject("request"),
            SignatureInsertedMessage s when s.RequestId != _requestId || _phase != Phase.Requested => BridgeResult.Reject("request"),
            SaveWrittenMessage or SaveFailedMessage or SignatureInsertedMessage => Mark(() =>
            {
                _phase = Phase.None;
                _requestId = 0;
            }, message),
            _ => BridgeResult.Accept(message),
        };
    }

    BridgeResult Mismatch()
    {
        VersionMismatch = true;
        return BridgeResult.Reject("pdf.js version");
    }

    static BridgeResult Mark(Action set, BridgeMessage m)
    {
        set();
        return BridgeResult.Accept(m);
    }

    // Query and fragment of the source are ignored; scheme, host and path must match exactly.
    bool IsOwnViewer(string? source) =>
        source is not null && source.StartsWith(_viewer, StringComparison.Ordinal)
        && (source.Length == _viewer.Length || source[_viewer.Length] is '?' or '#');

    static BridgeMessage? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
            if (!props.TryAdd(p.Name, p.Value)) return null; // duplicate property
        if (!props.TryGetValue("v", out var v) || !TryInt(v, out var version) || version != 1) return null;
        if (!props.TryGetValue("type", out var t) || t.ValueKind != JsonValueKind.String) return null;
        int Int(string name) => TryInt(props[name], out var i) ? i : -1;
        return t.GetString() switch
        {
            "ready" when Keys(props, "pdfjsVersion") && Str(props["pdfjsVersion"]) is { } ver => new ReadyMessage(ver),
            "loaded" when Keys(props, "numPages", "fingerprint") && Int("numPages") is >= 1 and <= MaxPages
                && Str(props["fingerprint"]) is { } fp && IsFingerprint(fp) => new LoadedMessage(Int("numPages"), fp),
            "loadFailed" when Keys(props, "reason") && Str(props["reason"]) is { } r && s_loadFailedReasons.Contains(r, StringComparer.Ordinal)
                => new LoadFailedMessage(r),
            "modified" when Keys(props, "seq") && Int("seq") >= 1 => new ModifiedMessage(Int("seq")),
            "saveReady" when Keys(props, "requestId", "size") && Int("requestId") >= 1 && Int("size") is >= MinSaveSize and <= MaxSaveSize
                => new SaveReadyMessage(Int("requestId"), Int("size")),
            "saveWritten" when Keys(props, "requestId") && Int("requestId") >= 1 => new SaveWrittenMessage(Int("requestId")),
            "saveFailed" when Keys(props, "requestId", "reason") && Int("requestId") >= 1 && Str(props["reason"]) is { } why
                && s_saveFailedReasons.Contains(why, StringComparer.Ordinal) => new SaveFailedMessage(Int("requestId"), why),
            "pref" when Keys(props, "name", "value") && Str(props["name"]) is { } name && PrefValue(name, props["value"]) is { } value
                => new PrefMessage(name, value),
            "signatureInserted" when Keys(props, "requestId", "ok") && Int("requestId") >= 1 && props["ok"].ValueKind is JsonValueKind.True or JsonValueKind.False
                => new SignatureInsertedMessage(Int("requestId"), props["ok"].GetBoolean()),
            "checked" when Keys(props, "seq") && Int("seq") >= 1 => new CheckedMessage(Int("seq")),
            "filesDropped" when Keys(props) => new FilesDroppedMessage(),
            "lastPage" when Keys(props, "page") && Int("page") is >= 1 and <= MaxPages => new LastPageMessage(Int("page")),
            "pagesState" when Keys(props, "altered", "count") && Bool(props["altered"]) is { } altered && Int("count") is >= 1 and <= MaxPages
                => new PagesStateMessage(altered, Int("count")),
            "pagesTools" when Keys(props, "level", "reason") && Str(props["level"]) is { } level && Str(props["reason"]) is { } reason
                && s_pagesTools.Contains((level, reason)) => new PagesToolsMessage(level, reason),
            "pagesBlocked" when Keys(props, "reason") && Str(props["reason"]) is { } blocked && s_pagesBlockedReasons.Contains(blocked, StringComparer.Ordinal)
                => new PagesBlockedMessage(blocked),
            "pagesGuard" when Keys(props, "reason") && Str(props["reason"]) is { } guard && s_pagesGuardReasons.Contains(guard, StringComparer.Ordinal)
                => new PagesGuardMessage(guard),
            "annotateBlocked" when Keys(props) => new AnnotateBlockedMessage(),
            "saveFirst" when Keys(props, "action") && Str(props["action"]) is "pages" or "annotate" => new SaveFirstMessage(Str(props["action"])!),
            "pagesMenu" when Keys(props, "x", "y") && Int("x") is >= 0 and <= MaxPoint && Int("y") is >= 0 and <= MaxPoint => new PagesMenuMessage(Int("x"), Int("y")),
            "pagesMenuDismiss" when Keys(props) => new PagesMenuDismissMessage(),
            "insertRequest" when Keys(props, "after") && Int("after") is >= 1 and <= MaxPages => new InsertRequestMessage(Int("after")),
            "exportRequest" when Keys(props, "count") && Int("count") is >= 1 and <= MaxPages => new ExportRequestMessage(Int("count")),
            "rotateRequest" when Keys(props, "count", "turns") && Int("count") is >= 1 and <= MaxPages && Int("turns") is 1 or 3
                => new RotateRequestMessage(Int("count"), Int("turns")),
            "combineRequest" when Keys(props) => new CombineRequestMessage(),
            "passwordRequest" when Keys(props) => new PasswordRequestMessage(),
            "ocrRequest" when Keys(props) => new OcrRequestMessage(),
            "ocrPageReady" when Keys(props, "requestId", "width", "height") && Int("requestId") >= 1 && Int("width") is >= 1 and <= MaxOcrSide
                && Int("height") is >= 1 and <= MaxOcrSide && (long)Int("width") * Int("height") <= MaxOcrPixels => new OcrPageReadyMessage(Int("requestId"), Int("width"), Int("height")),
            "ocrPageWritten" when Keys(props, "requestId") && Int("requestId") >= 1 => new OcrPageWrittenMessage(Int("requestId")),
            "ocrPageFailed" when Keys(props, "requestId", "reason") && Int("requestId") >= 1 && Str(props["reason"]) is "hasText" or "unsaved" or "failed"
                => new OcrPageFailedMessage(Int("requestId"), Str(props["reason"])!),
            "pageOrderReady" when Keys(props, "requestId", "count") && Int("requestId") >= 1 && Int("count") is >= 1 and <= MaxPages
                => new PageOrderReadyMessage(Int("requestId"), Int("count")),
            "pagesPolicyApplied" when Keys(props, "seq") && Int("seq") >= 1 => new PagesPolicyAppliedMessage(Int("seq")),
            "pageOrderWritten" when Keys(props, "requestId") && Int("requestId") >= 1 => new PageOrderWrittenMessage(Int("requestId")),
            "pageOrderFailed" when Keys(props, "requestId", "reason") && Int("requestId") >= 1 && Str(props["reason"]) is { } failure
                && s_pageOrderFailedReasons.Contains(failure, StringComparer.Ordinal) => new PageOrderFailedMessage(Int("requestId"), failure),
            "textModeRequest" when Keys(props) => new TextModeRequestMessage(),
            "textPick" when Keys(props, "seq", "page") && Int("seq") >= 1 && Int("page") is >= 1 and <= MaxPages => new TextPickMessage(Int("seq"), Int("page")),
            "textState" when Keys(props, "editing", "changed") && Bool(props["editing"]) is { } editing && Bool(props["changed"]) is { } changed
                => new TextStateMessage(editing, changed),
            "textRefused" when Keys(props, "reason") && Str(props["reason"]) is { } refused && s_textRefusedReasons.Contains(refused, StringComparer.Ordinal)
                => new TextRefusedMessage(refused),
            "textApply" when Keys(props, "seq", "size") && Int("seq") >= 1 && Int("size") is >= 8 and <= MaxTextEditSize
                => new TextApplyMessage(Int("seq"), Int("size")),
            "textWritten" when Keys(props, "seq") && Int("seq") >= 1 => new TextWrittenMessage(Int("seq")),
            "textVerified" when Keys(props, "seq", "ok") && Int("seq") >= 1 && Bool(props["ok"]) is { } verified => new TextVerifiedMessage(Int("seq"), verified),
            "redactRequest" when Keys(props) => new RedactRequestMessage(),
            "redactPrint" when Keys(props) => new RedactPrintMessage(),
            "redactMarks" when Keys(props, "page", "count") && Int("page") is >= 1 and <= MaxPages && Int("count") is >= 0 and <= MaxMarks
                => new RedactMarksMessage(Int("page"), Int("count")),
            "redactPageReady" when Keys(props, "requestId", "width", "height", "scale", "format", "size") && Int("requestId") >= 1 && Str(props["format"]) is { } format
                && Int("width") is >= 1 and <= MaxRedactSide && Int("height") is >= 1 and <= MaxRedactSide && Int("scale") is >= 1 and <= MaxRedactScale
                && RedactSize(format, Int("width"), Int("height"), Int("size"))
                => new RedactPageReadyMessage(Int("requestId"), Int("width"), Int("height"), Int("scale"), format, Int("size")),
            "redactPageWritten" when Keys(props, "requestId") && Int("requestId") >= 1 => new RedactPageWrittenMessage(Int("requestId")),
            "redactPageFailed" when Keys(props, "requestId") && Int("requestId") >= 1 => new RedactPageFailedMessage(Int("requestId")),
            "redactFound" when Keys(props, "requestId", "page") && Int("requestId") >= 1 && Int("page") is >= 1 and <= MaxPages
                => new RedactFoundMessage(Int("requestId"), Int("page")),
            "redactChecked" when Keys(props, "requestId", "ok", "inName") && Int("requestId") >= 1 && Bool(props["ok"]) is { } sound && Bool(props["inName"]) is { } inName
                => new RedactCheckedMessage(Int("requestId"), sound, inName),
            "viewState" when Keys(props, "page", "pages", "zoom", "fit", "tool", "hand", "scroll", "spread", "side", "views", "ticked", "tickedPage", "undo", "redo", "selected", "paste")
                && Int("page") is >= 1 and <= MaxPages && Int("pages") is >= 1 and <= MaxPages && Int("zoom") is >= 10 and <= 1000
                && Str(props["fit"]) is { } fit && (fit == "custom" || ZoomPresets.Contains(fit, StringComparer.Ordinal))
                && Str(props["tool"]) is { } tool && s_tools.Contains(tool, StringComparer.Ordinal) && Int("scroll") is >= 0 and <= 3 && Int("spread") is >= 0 and <= 2
                && Int("side") is >= 0 and <= 4 && Int("views") is >= 0 and <= 7 && Int("ticked") is >= 0 and <= MaxPages && Int("tickedPage") is >= 0 and <= MaxPages
                && Bool(props["hand"]) is { } hand && Bool(props["undo"]) is { } undo && Bool(props["redo"]) is { } redo && Bool(props["selected"]) is { } selected
                && Bool(props["paste"]) is { } paste
                => new ViewStateMessage(Int("page"), Int("pages"), Int("zoom"), fit, tool, hand, Int("scroll"), Int("spread"), Int("side"), Int("views"), Int("ticked"), Int("tickedPage"),
                    undo, redo, selected, paste),
            _ => null,
        };
    }

    // F28: exactly the pixels of the picture, or a JPEG no larger than them.
    static bool RedactSize(string format, int width, int height, int size)
    {
        var pixels = (long)width * height;
        return pixels <= MaxRedactPixels && format switch
        {
            "grey" => size == pixels,
            "rgb" => size == 3 * pixels,
            "jpeg" => size >= 4 && size <= 3 * pixels,
            _ => false,
        };
    }

    // The typed value of a preference, or null when the name is unknown or the value out of its closed range.
    public static object? PrefValue(string name, JsonElement value)
    {
        if (s_intPrefs.TryGetValue(name, out var range)) return TryInt(value, out var i) && i >= range.Min && i <= range.Max ? i : null;
        if (s_colorPrefs.Contains(name, StringComparer.Ordinal)) return Str(value) is { } c && IsColor(c) ? c : null;
        if (name != "defaultZoom") return null;
        if (TryInt(value, out var percent)) return percent is >= 10 and <= 1000 ? percent : null;
        return Str(value) is { } preset && ZoomPresets.Contains(preset, StringComparer.Ordinal) ? preset : null;
    }

    public static bool IsColor(string s) => s.Length == 7 && s[0] == '#' && s.Skip(1).All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f' or >= 'A' and <= 'F');

    // Exactly v, type and the given fields.
    static bool Keys(Dictionary<string, JsonElement> props, params string[] fields) =>
        props.Count == fields.Length + 2 && fields.All(props.ContainsKey);

    static string? Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    static bool? Bool(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    // JSON integer literal only: no fraction, exponent or string.
    public static bool TryInt(JsonElement e, out int value)
    {
        value = 0;
        if (e.ValueKind != JsonValueKind.Number) return false;
        var raw = e.GetRawText();
        var digits = raw.StartsWith('-') ? raw[1..] : raw;
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || (digits.Length > 1 && digits[0] == '0')) return false;
        return int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    public static bool IsFingerprint(string s) => s.Length == 32 && s.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
