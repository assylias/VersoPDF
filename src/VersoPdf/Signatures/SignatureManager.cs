using VersoPdf.App;
using VersoPdf.Flatten;
using VersoPdf.Localization;
using VersoPdf.Resilience;
using VersoPdf.Windowing;

namespace VersoPdf.Signatures;

// F19: the logic of "Manage signatures", without any window; the dialog (SignatureManagerForm) and the test prompt
// call it with the opaque ids of Items (read again after every action). add / openFolder / create (F32): the window's commands.
// canUse: a signature can be inserted in the active document now, as from the Sign menu.
public sealed class SignatureManager(SignatureStore store, SettingsStore settings, IUserPrompt prompt, Action? add = null, Action? openFolder = null, Action? create = null,
    Func<bool>? canUse = null)
{
    IReadOnlyList<SignatureImage> _items = [];

    public IReadOnlyList<SignatureImage> Items => _items;

    public SignatureImage? EffectiveDefault => SignatureMenu.EffectiveDefault(_items, settings.LoadDefaultSignature());

    public void Refresh() => _items = store.List();

    public void SetDefault(string id)
    {
        if (Find(id) is not { } image) return;
        Save(image.DisplayName);
    }

    // Asks the new name (without extension); refuses it with a clear message, or renames the file (extension kept).
    public void Rename(IWin32Window? owner, string id)
    {
        if (Find(id) is not { } image) return;
        var current = Path.GetFileNameWithoutExtension(image.DisplayName);
        if (prompt.AskText(owner, "signatureRename", Strings.SignatureRenameTitle, current) is not { } typed) return;
        var check = SignatureNames.Validate(typed, image.DisplayName, _items.Select(s => s.DisplayName), store.Directory);
        if (check == SignatureNameCheck.Unchanged) return;
        if (check != SignatureNameCheck.Ok)
        {
            Refuse(owner, check, typed);
            return;
        }
        var wasDefault = IsSavedDefault(image);
        switch (store.Rename(image.Id, typed))
        {
            case RenameOutcome.Renamed:
                if (wasDefault) Save(SignatureNames.FileName(typed, image.DisplayName));
                break;
            case RenameOutcome.Taken:
                Refuse(owner, SignatureNameCheck.Taken, typed);
                break;
            case RenameOutcome.Missing:
                Missing(owner, image);
                break;
            default:
                prompt.ShowInfo(owner, "signatureRenameFailed", Strings.SignatureRenameFailed, "renameFailed");
                break;
        }
        Refresh();
    }

    // After a confirmation (Cancel by default), to the Recycle Bin; the saved default is removed with it.
    public void Delete(IWin32Window? owner, string id)
    {
        if (Find(id) is not { } image) return;
        if (!prompt.ConfirmContinue(owner, "signatureDelete", Strings.Format(Strings.SignatureDeleteConfirm, DisplayText.Sanitize(image.Label)))) return;
        var wasDefault = IsSavedDefault(image);
        if (store.Delete(image.Id))
        {
            if (wasDefault) Save(null);
        }
        else if (store.PathOf(image.Id) is not { } path || !File.Exists(path))
            Missing(owner, image);
        else
            prompt.ShowInfo(owner, "signatureDeleteFailed", Strings.SignatureDeleteFailed, "deleteFailed");
        Refresh();
    }

    public void Add()
    {
        add?.Invoke();
        Refresh();
    }

    public void OpenFolder() => openFolder?.Invoke();

    public bool CanUse => canUse?.Invoke() ?? false;

    // "Use": the signature the window inserts once the dialog has closed; none while signing is unavailable or the file is gone.
    public string? Chosen { get; private set; }

    public bool Use(string id)
    {
        if (!CanUse || Find(id) is not { } image) return false;
        Chosen = image.Id;
        return true;
    }

    // F32: a signature drawn or typed in the application.
    public void Create()
    {
        create?.Invoke();
        Refresh();
    }

    // The list as it is now (files added, renamed or removed by hand meanwhile).
    SignatureImage? Find(string id)
    {
        Refresh();
        return _items.FirstOrDefault(s => s.Id == id);
    }

    void Missing(IWin32Window? owner, SignatureImage image) =>
        prompt.ShowInfo(owner, "signatureMissing", Strings.Format(Strings.SignatureMissing, DisplayText.Sanitize(image.Label)));

    bool IsSavedDefault(SignatureImage image) => string.Equals(settings.LoadDefaultSignature(), image.DisplayName, StringComparison.OrdinalIgnoreCase);

    // An error is logged, never shown (F19).
    void Save(string? fileName)
    {
        try
        {
            settings.SaveDefaultSignature(fileName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("default signature", e);
        }
    }

    // kind signatureNameInvalid, code = the reason (empty, edges, char, reserved, tooLong, taken).
    void Refuse(IWin32Window? owner, SignatureNameCheck reason, string typed) =>
        prompt.ShowInfo(owner, "signatureNameInvalid", Explain(reason, typed), Code(reason));

    // Why a typed name is refused (also shown by the dialog that creates a signature, F32).
    public static string Explain(SignatureNameCheck reason, string typed) =>
        reason switch
        {
            SignatureNameCheck.Empty => Strings.SignatureNameEmpty,
            SignatureNameCheck.Edges => Strings.SignatureNameEdges,
            SignatureNameCheck.Char => Strings.Format(Strings.SignatureNameChar, Printable(SignatureNames.InvalidChar(typed))),
            SignatureNameCheck.Reserved => Strings.SignatureNameReserved,
            SignatureNameCheck.TooLong => Strings.SignatureNameTooLong,
            _ => Strings.Format(Strings.SignatureNameTaken, DisplayText.Sanitize(typed)),
        };

    // A control character is named by its code point, never printed.
    static string Printable(char? c) => c switch
    {
        null => "",
        < ' ' => "U+" + ((int)c.Value).ToString("X4", System.Globalization.CultureInfo.InvariantCulture),
        _ => c.Value.ToString(),
    };

    static string Code(SignatureNameCheck reason) => reason switch
    {
        SignatureNameCheck.Empty => "empty",
        SignatureNameCheck.Edges => "edges",
        SignatureNameCheck.Char => "char",
        SignatureNameCheck.Reserved => "reserved",
        SignatureNameCheck.TooLong => "tooLong",
        _ => "taken",
    };
}
