using System.Text.Json;
using System.Text.Json.Nodes;
using VersoPdf.App;
using VersoPdf.Signatures;
using VersoPdf.Windowing;
using Xunit;

namespace VersoPdf.Tests;

// F19 (U-F19-01..05). API contract (assumed names are marked "assumed"):
//   namespace VersoPdf.Signatures
//     SignatureImage(Id, DisplayName) gains Label (file name without extension; "Marie (png)" when two files share a name).
//     enum SignatureNameCheck { Ok, Unchanged, Empty, Edges, Char, Reserved, TooLong, Taken }                       (assumed)
//     static class SignatureNames : static SignatureNameCheck Validate(string newName, string currentFile, IReadOnlyList<string> existingFiles)
//         newName: without extension; currentFile: file name with extension ("a.png"); existingFiles: every signature file name, current included.
//     enum RenameOutcome { Renamed, Taken, Missing, Failed }                                                           (assumed)
//     interface IRecycleBin { bool Send(string path); }  true = the file went to the Recycle Bin                       (assumed)
//     SignatureStore(string directory, IRecycleBin recycleBin) ; RenameOutcome Rename(string id, string newName) ; bool Delete(string id)
//     static class SignatureMenu : static SignatureImage? EffectiveDefault(IReadOnlyList<SignatureImage> list, string? savedFileName)
//     SignatureManager(SignatureStore store, SettingsStore settings, IUserPrompt prompt)                              (assumed)
//         void SetDefault(string id) ; void Rename(IWin32Window? owner, string id) ; void Delete(IWin32Window? owner, string id)
//   namespace VersoPdf.Windowing  SettingsStore : string? LoadDefaultSignature() ; void SaveDefaultSignature(string? fileName) (null removes the key)
//   namespace VersoPdf.App  IUserPrompt gains: string? AskText(IWin32Window? owner, string kind, string title, string initial)
//                                              void ManageSignatures(IWin32Window? owner, SignatureManager manager)
public class SignatureNamesTests
{
    static readonly string[] Files = ["a.png", "Marie.jpg"];

    [Trait("Req", "F19")]
    [Theory] // U-F19-01 refusals, each with its own reason
    [InlineData("", SignatureNameCheck.Empty)]
    [InlineData(" a", SignatureNameCheck.Edges)]
    [InlineData("a ", SignatureNameCheck.Edges)]
    [InlineData("a.", SignatureNameCheck.Edges)]
    [InlineData(".", SignatureNameCheck.Edges)]
    [InlineData("a/b", SignatureNameCheck.Char)]
    [InlineData("a\\b", SignatureNameCheck.Char)]
    [InlineData("a:b", SignatureNameCheck.Char)]
    [InlineData("a*", SignatureNameCheck.Char)]
    [InlineData("a<b", SignatureNameCheck.Char)]
    [InlineData("a>b", SignatureNameCheck.Char)]
    [InlineData("a\"b", SignatureNameCheck.Char)]
    [InlineData("a|b", SignatureNameCheck.Char)]
    [InlineData("a?b", SignatureNameCheck.Char)]
    [InlineData("a\u0007", SignatureNameCheck.Char)]
    [InlineData("a\u001f", SignatureNameCheck.Char)]
    [InlineData("CON", SignatureNameCheck.Reserved)]
    [InlineData("con", SignatureNameCheck.Reserved)]
    [InlineData("Con.x", SignatureNameCheck.Reserved)]
    [InlineData("PRN", SignatureNameCheck.Reserved)]
    [InlineData("AUX", SignatureNameCheck.Reserved)]
    [InlineData("NUL", SignatureNameCheck.Reserved)]
    [InlineData("COM1", SignatureNameCheck.Reserved)]
    [InlineData("COM9", SignatureNameCheck.Reserved)]
    [InlineData("LPT1", SignatureNameCheck.Reserved)]
    [InlineData("LPT9", SignatureNameCheck.Reserved)]
    [InlineData("COM0", SignatureNameCheck.Reserved)]
    [InlineData("LPT0", SignatureNameCheck.Reserved)]
    [InlineData("com0.txt", SignatureNameCheck.Reserved)]
    [InlineData("COM\u00b9", SignatureNameCheck.Reserved)]
    [InlineData("LPT\u00b2", SignatureNameCheck.Reserved)]
    [InlineData("COM\u00b3", SignatureNameCheck.Reserved)]
    public void U_F19_01_invalid_names_are_refused_with_the_right_reason(string name, SignatureNameCheck reason) =>
        Assert.Equal(reason, SignatureNames.Validate(name, "a.png", Files));

    [Trait("Req", "F19")]
    [Fact] // U-F19-01 length: 100 characters at most
    public void U_F19_01_a_name_of_101_characters_is_too_long_and_one_of_100_is_fine()
    {
        Assert.Equal(SignatureNameCheck.TooLong, SignatureNames.Validate(new string('x', 101), "a.png", Files));
        Assert.Equal(SignatureNameCheck.Ok, SignatureNames.Validate(new string('x', 100), "a.png", Files));
    }

    [Trait("Req", "F19")]
    [Theory] // U-F19-01 accepted
    [InlineData("NUL1")]
    [InlineData("Console")]
    [InlineData("Marie 2")]
    [InlineData("\u00c9t\u00e9")]
    public void U_F19_01_valid_names_are_accepted(string name) =>
        Assert.Equal(SignatureNameCheck.Ok, SignatureNames.Validate(name, "a.png", Files));

    [Trait("Req", "F19")]
    [Fact] // U-F19-01: another signature with the same name without extension, any case, any accepted extension
    public void U_F19_01_a_name_used_by_another_signature_is_taken_whatever_its_extension_and_case()
    {
        Assert.Equal(SignatureNameCheck.Taken, SignatureNames.Validate("marie", "a.png", Files));
        Assert.Equal(SignatureNameCheck.Taken, SignatureNames.Validate("MARIE", "a.png", Files));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-01: a case-only change of the same file is accepted; the same name is "unchanged"
    public void U_F19_01_a_case_only_change_is_accepted_and_the_same_name_changes_nothing()
    {
        Assert.Equal(SignatureNameCheck.Ok, SignatureNames.Validate("A", "a.png", Files));
        Assert.Equal(SignatureNameCheck.Unchanged, SignatureNames.Validate("a", "a.png", Files));
    }
}

public sealed class SignatureStoreStep9Tests : IDisposable
{
    readonly TempDir _dir = new();
    readonly RecordingBin _bin = new();

    public void Dispose() => _dir.Dispose();

    sealed class RecordingBin : IRecycleBin
    {
        public List<string> Sent { get; } = [];
        public bool Result { get; set; } = true;

        // The real Recycle Bin removes the file from its folder; the store checks that it is gone.
        public bool Send(string path)
        {
            Sent.Add(path);
            if (Result) File.Delete(path);
            return Result;
        }
    }

    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
    static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    string Put(string name, byte[]? bytes = null)
    {
        var path = _dir.File(name);
        File.WriteAllBytes(path, bytes ?? (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? Png : Jpg));
        return path;
    }

    SignatureStore Store() => new(_dir.Path, _bin);

    [Trait("Req", "F19")]
    [Fact] // U-F19-02 labels
    public void U_F19_02_the_label_is_the_file_name_without_extension()
    {
        Put("a.png");
        Put("Signature de Marie.jpeg");
        var items = Store().List();
        Assert.Equal(["a", "Signature de Marie"], items.Select(i => i.Label).ToArray());
        Assert.Equal(["a.png", "Signature de Marie.jpeg"], items.Select(i => i.DisplayName).ToArray());   // the technical key keeps its extension
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02: two files with the same name without extension stay distinguishable
    public void U_F19_02_two_files_with_the_same_stem_get_their_extension_in_the_label()
    {
        Put("Marie.png");
        Put("Marie.jpg");
        var labels = Store().List().Select(i => i.Label).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["Marie (jpg)", "Marie (png)"], labels);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02 rename
    public void U_F19_02_rename_keeps_the_extension_and_the_opaque_id()
    {
        Put("a.png");
        var store = Store();
        var id = Assert.Single(store.List()).Id;
        Assert.Equal(RenameOutcome.Renamed, store.Rename(id, "Bob"));
        Assert.True(File.Exists(_dir.File("Bob.png")));
        Assert.False(File.Exists(_dir.File("a.png")));
        Assert.Equal(Png, store.TryGet(id)!.Bytes);                       // the same id now reads the new path
        var again = Assert.Single(store.List());
        Assert.Equal(id, again.Id);
        Assert.Equal("Bob.png", again.DisplayName);
        Assert.Equal("Bob", again.Label);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02: a case-only rename works on Windows' case-insensitive file system
    public void U_F19_02_rename_can_change_only_the_case()
    {
        Put("a.png");
        var store = Store();
        var id = store.List()[0].Id;
        Assert.Equal(RenameOutcome.Renamed, store.Rename(id, "A"));
        Assert.Equal("A.png", Assert.Single(Directory.GetFiles(_dir.Path)) is var f ? Path.GetFileName(f) : "");
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02: a file created in the meantime is never overwritten
    public void U_F19_02_rename_never_overwrites_a_file_that_appeared_meanwhile()
    {
        Put("a.png");
        var store = Store();
        var id = store.List()[0].Id;
        var other = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9, 9 };
        Put("Bob.png", other);                                              // created after the list was read
        Assert.Equal(RenameOutcome.Taken, store.Rename(id, "Bob"));
        Assert.Equal(other, File.ReadAllBytes(_dir.File("Bob.png")));
        Assert.Equal(Png, File.ReadAllBytes(_dir.File("a.png")));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02: file removed by hand
    public void U_F19_02_rename_of_a_file_that_disappeared_reports_missing()
    {
        var path = Put("a.png");
        var store = Store();
        var id = store.List()[0].Id;
        File.Delete(path);
        Assert.Equal(RenameOutcome.Missing, store.Rename(id, "Bob"));
        Assert.False(File.Exists(_dir.File("Bob.png")));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02 delete
    public void U_F19_02_delete_hands_the_path_to_the_recycle_bin_and_forgets_the_id()
    {
        var path = Put("a.png");
        Put("b.jpg");
        var store = Store();
        var id = store.List().First(i => i.DisplayName == "a.png").Id;
        Assert.True(store.Delete(id));
        Assert.Equal([path], _bin.Sent.ToArray());
        Assert.Null(store.TryGet(id));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-02: the Recycle Bin refused (or would have destroyed the file): the id stays valid
    public void U_F19_02_a_refused_deletion_keeps_the_signature()
    {
        Put("a.png");
        _bin.Result = false;
        var store = Store();
        var id = store.List()[0].Id;
        Assert.False(store.Delete(id));
        Assert.NotNull(store.TryGet(id));
    }
}

public class SignatureMenuTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    sealed class NoBin : IRecycleBin
    {
        public bool Send(string path) => false;
    }

    IReadOnlyList<SignatureImage> List(params string[] names)
    {
        foreach (var n in names)
            File.WriteAllBytes(_dir.File(n), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1]);
        return new SignatureStore(_dir.Path, new NoBin()).List();
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-03
    public void U_F19_03_the_saved_default_wins_when_present_whatever_its_case()
    {
        var list = List("a.png", "b.png");
        Assert.Equal("b.png", SignatureMenu.EffectiveDefault(list, "B.PNG")!.DisplayName);
        Assert.Equal("a.png", SignatureMenu.EffectiveDefault(list, "a.png")!.DisplayName);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-03
    public void U_F19_03_a_missing_default_falls_back_to_the_only_signature_else_to_none()
    {
        Assert.Equal("a.png", SignatureMenu.EffectiveDefault(List("a.png"), "gone.png")!.DisplayName);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-03
    public void U_F19_03_several_signatures_without_a_usable_default_give_none()
    {
        var two = List("a.png", "b.png");
        Assert.Null(SignatureMenu.EffectiveDefault(two, "gone.png"));
        Assert.Null(SignatureMenu.EffectiveDefault(two, null));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-03
    public void U_F19_03_no_signature_gives_none_and_a_null_default_with_one_signature_gives_it()
    {
        Assert.Null(SignatureMenu.EffectiveDefault([], "a.png"));
        Assert.Null(SignatureMenu.EffectiveDefault([], null));
        Assert.Equal("a.png", SignatureMenu.EffectiveDefault(List("a.png"), null)!.DisplayName);
    }
}

public sealed class DefaultSignatureSettingsTests : IDisposable
{
    readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    SettingsStore Store(string? json = null)
    {
        var path = _dir.File("settings.json");
        if (json != null) File.WriteAllText(path, json);
        return new SettingsStore(path);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-04 round trip, other keys kept
    public void U_F19_04_defaultSignature_round_trips_and_other_keys_are_kept()
    {
        var store = Store("{\"window\":{\"x\":1},\"recentFiles\":[\"C:\\\\a.pdf\"]}");
        Assert.Null(store.LoadDefaultSignature());
        store.SaveDefaultSignature("Bob.png");
        Assert.Equal("Bob.png", Store().LoadDefaultSignature());
        var root = JsonNode.Parse(File.ReadAllText(_dir.File("settings.json")))!.AsObject();
        Assert.NotNull(root["window"]);
        Assert.NotNull(root["recentFiles"]);
        Assert.Equal("Bob.png", root["defaultSignature"]!.GetValue<string>());
        store.SaveDefaultSignature(null);                                   // deleting the default signature removes the key
        Assert.False(JsonNode.Parse(File.ReadAllText(_dir.File("settings.json")))!.AsObject().ContainsKey("defaultSignature"));
    }

    [Trait("Req", "F19")]
    [Theory] // U-F19-04: refused at read time
    [InlineData("\"..\\\\x.png\"")]
    [InlineData("\"a.gif\"")]
    [InlineData("\"C:\\\\a.png\"")]
    [InlineData("\"sub/a.png\"")]
    [InlineData("\"a?.png\"")]
    [InlineData("\"\"")]
    [InlineData("12")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("null")]
    public void U_F19_04_invalid_stored_values_read_as_null(string valueJson) =>
        Assert.Null(Store("{\"defaultSignature\":" + valueJson + "}").LoadDefaultSignature());

    [Trait("Req", "F19")]
    [Fact] // U-F19-04: 255 characters at most
    public void U_F19_04_the_length_limit_is_255_characters()
    {
        var ok = new string('a', 251) + ".png";
        var tooLong = new string('a', 252) + ".png";
        Assert.Equal(255, ok.Length);
        Assert.Equal(ok, Store("{\"defaultSignature\":" + JsonSerializer.Serialize(ok) + "}").LoadDefaultSignature());
        Assert.Null(Store("{\"defaultSignature\":" + JsonSerializer.Serialize(tooLong) + "}").LoadDefaultSignature());
    }

    [Trait("Req", "F19")]
    [Theory] // extensions accepted (any case)
    [InlineData("a.png")]
    [InlineData("a.JPG")]
    [InlineData("a b.jpeg")]
    public void U_F19_04_png_jpg_and_jpeg_names_are_accepted(string name) =>
        Assert.Equal(name, Store("{\"defaultSignature\":" + JsonSerializer.Serialize(name) + "}").LoadDefaultSignature());
}

// U-F19-05: the headless controller of the "Manage signatures" dialog, with a scripted prompt, a temporary store and a fake Recycle Bin.
public sealed class SignatureManagerTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly PromptStub _prompt = new();
    readonly Bin _bin = new();
    readonly SettingsStore _settings;
    readonly SignatureStore _store;
    readonly SignatureManager _manager;

    public SignatureManagerTests()
    {
        _settings = new SettingsStore(_dir.File("settings.json"));
        Directory.CreateDirectory(_dir.File("signatures"));
        _store = new SignatureStore(_dir.File("signatures"), _bin);
        _manager = new SignatureManager(_store, _settings, _prompt);
    }

    public void Dispose() => _dir.Dispose();

    sealed class Bin : IRecycleBin
    {
        public List<string> Sent { get; } = [];

        public bool Send(string path)
        {
            Sent.Add(path);
            File.Delete(path);
            return true;
        }
    }

    sealed record Shown(string Kind, string Text, string? Code);

    // Answers are queued per call: AskText returns the next text answer, ConfirmContinue the next yes/no.
    sealed class PromptStub : IUserPrompt
    {
        public Queue<string?> Texts { get; } = new();
        public Queue<bool> Confirms { get; } = new();
        public List<Shown> Boxes { get; } = [];

        public string? AskText(IWin32Window? owner, string kind, string title, string initial)
        {
            Boxes.Add(new Shown("askText:" + kind, initial, null));
            return Texts.Count > 0 ? Texts.Dequeue() : null;
        }

        public bool ConfirmContinue(IWin32Window? owner, string kind, string text, string? continueLabel = null)
        {
            Boxes.Add(new Shown(kind, text, null));
            return Confirms.Count > 0 && Confirms.Dequeue();
        }

        public void ShowInfo(IWin32Window? owner, string kind, string text, string? code = null) => Boxes.Add(new Shown(kind, text, code));
        public void ShowError(IWin32Window? owner, string text) => Boxes.Add(new Shown("error", text, null));
        public void ShowSaveError(IWin32Window? owner, string code, string text) => Boxes.Add(new Shown("saveError", text, code));
        public void ManageSignatures(IWin32Window? owner, SignatureManager manager) => throw new NotSupportedException();
        public string? AskOpenFile(IWin32Window? owner, FileDialogRequest request) => null;
        public string? AskSaveFile(IWin32Window? owner, FileDialogRequest request) => null;
        public string? AskSaveAttachment(IWin32Window? owner, FileDialogRequest request) => null;
        public SaveChoice AskSaveChanges(IWin32Window? owner, string documentName) => SaveChoice.Cancel;
        public ExternalChangeChoice AskExternalChange(IWin32Window? owner, string documentName) => ExternalChangeChoice.Cancel;
        public bool ConfirmExternal(IWin32Window? owner, string text) => false;
        public bool ConfirmDiscard(IWin32Window? owner, string documentName) => false;
    }

    string Id(string fileName) => _store.List().First(i => i.DisplayName == fileName).Id;

    void Seed(params string[] names)
    {
        foreach (var n in names)
            File.WriteAllBytes(_dir.File("signatures\\" + n), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2]);
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05
    public void U_F19_05_set_as_default_writes_the_file_name()
    {
        Seed("a.png", "b.png");
        _manager.SetDefault(Id("b.png"));
        Assert.Equal("b.png", _settings.LoadDefaultSignature());
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05
    public void U_F19_05_renaming_the_default_signature_updates_defaultSignature()
    {
        Seed("a.png", "b.png");
        _settings.SaveDefaultSignature("b.png");
        _prompt.Texts.Enqueue("Bob");
        _manager.Rename(null, Id("b.png"));
        Assert.True(File.Exists(_dir.File("signatures\\Bob.png")));
        Assert.Equal("Bob.png", _settings.LoadDefaultSignature());
        Assert.Contains(_prompt.Boxes, b => b.Kind == "askText:signatureRename" && b.Text == "b");   // proposed: the label
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05
    public void U_F19_05_renaming_another_signature_keeps_defaultSignature()
    {
        Seed("a.png", "b.png");
        _settings.SaveDefaultSignature("b.png");
        _prompt.Texts.Enqueue("Zed");
        _manager.Rename(null, Id("a.png"));
        Assert.Equal("b.png", _settings.LoadDefaultSignature());
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05
    public void U_F19_05_deleting_the_default_signature_removes_the_key()
    {
        Seed("a.png", "b.png");
        _settings.SaveDefaultSignature("b.png");
        _prompt.Confirms.Enqueue(true);
        _manager.Delete(null, Id("b.png"));
        Assert.Equal([_dir.File("signatures\\b.png")], _bin.Sent.ToArray());
        Assert.Null(_settings.LoadDefaultSignature());
        Assert.Contains(_prompt.Boxes, b => b.Kind == "signatureDelete" && b.Text.Contains('b'));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05
    public void U_F19_05_cancelling_the_confirmation_deletes_nothing()
    {
        Seed("a.png");
        _settings.SaveDefaultSignature("a.png");
        _prompt.Confirms.Enqueue(false);
        _manager.Delete(null, Id("a.png"));
        Assert.Empty(_bin.Sent);
        Assert.True(File.Exists(_dir.File("signatures\\a.png")));
        Assert.Equal("a.png", _settings.LoadDefaultSignature());
    }

    [Trait("Req", "F19")]
    [Theory] // U-F19-05: an invalid name is a clear message and no file changes
    [InlineData("CON")]
    [InlineData("x:y")]
    [InlineData(" x")]
    [InlineData("")]
    public void U_F19_05_an_invalid_name_shows_signatureNameInvalid_and_changes_no_file(string typed)
    {
        Seed("a.png");
        _prompt.Texts.Enqueue(typed);
        _manager.Rename(null, Id("a.png"));
        var box = Assert.Single(_prompt.Boxes, b => b.Kind == "signatureNameInvalid");
        Assert.False(string.IsNullOrWhiteSpace(box.Text));
        Assert.Equal(["a.png"], Directory.GetFiles(_dir.File("signatures")).Select(Path.GetFileName).ToArray());
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05: cancelling the name box changes nothing and says nothing
    public void U_F19_05_cancelling_the_name_box_does_nothing()
    {
        Seed("a.png");
        _prompt.Texts.Enqueue(null);
        _manager.Rename(null, Id("a.png"));
        Assert.DoesNotContain(_prompt.Boxes, b => b.Kind == "signatureNameInvalid");
        Assert.True(File.Exists(_dir.File("signatures\\a.png")));
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-06: "Use" chooses a signature only while one can be inserted, and only one that is still there
    public void U_F19_06_use_chooses_a_signature_only_when_signing_is_possible()
    {
        Seed("a.png", "b.png");
        var allowed = false;
        var manager = new SignatureManager(_store, _settings, _prompt, canUse: () => allowed);
        manager.Refresh();
        Assert.False(manager.Use(Id("b.png")));
        Assert.Null(manager.Chosen);

        allowed = true;
        Assert.False(manager.Use("0123456789abcdef"));
        Assert.Null(manager.Chosen);
        Assert.True(manager.Use(Id("b.png")));
        Assert.Equal(Id("b.png"), manager.Chosen);
        Assert.False(_manager.CanUse); // a caller that gives no canUse: never
    }

    [Trait("Req", "F19")]
    [Fact] // U-F19-05: a name used by another signature is refused with the same kind
    public void U_F19_05_a_taken_name_shows_signatureNameInvalid()
    {
        Seed("a.png", "b.png");
        _prompt.Texts.Enqueue("B");
        _manager.Rename(null, Id("a.png"));
        Assert.Single(_prompt.Boxes, b => b.Kind == "signatureNameInvalid");
        Assert.True(File.Exists(_dir.File("signatures\\a.png")));
        Assert.True(File.Exists(_dir.File("signatures\\b.png")));
    }
}
