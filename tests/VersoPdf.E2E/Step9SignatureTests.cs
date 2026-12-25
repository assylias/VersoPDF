using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace VersoPdf.E2E;

// F19: manage signatures (E-F19-01..05). Test-mode contract: see Step9Helpers.cs. Images live in <data-root>\signatures.
public class ManageSignaturesE2ETests
{
    // First bytes of a JPEG: enough for the host (it never decodes an image, F7); these tests never insert it.
    static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00];

    // Real PNGs (b, c, ...) made by mutool, a fake JPEG for a.jpg, written into <data-root>\signatures before the launch.
    static Action<string> Seed(string temp, string defaultFile, params string[] names) => root =>
    {
        var folder = Path.Combine(root, "signatures");
        Directory.CreateDirectory(folder);
        foreach (var n in names)
        {
            if (n.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) File.WriteAllBytes(Path.Combine(folder, n), FakeJpeg);
            else File.Copy(S9.MakeSignaturePng(temp, "seed-" + n), Path.Combine(folder, n));
        }
        if (defaultFile.Length > 0) S9.WriteSettings(root, new JsonObject { ["defaultSignature"] = defaultFile, ["restoreSession"] = false });
        else S9.WriteSettings(root, new JsonObject { ["restoreSession"] = false });
    };

    static async Task<(AppHost App, TempFiles Files)> OpenAsync(string defaultFile, params string[] names)
    {
        var files = new TempFiles();
        var doc = files.Pdf("doc.pdf");
        var app = await AppHost.LaunchAsync([doc], prepareDataRoot: Seed(files.Dir, defaultFile, names));
        await app.WaitForTabAsync("Ready");
        return (app, files);
    }

    static string[] Labels(JsonElement s) => [.. s.GetProperty("signatureItems").EnumerateArray().Select(i => i.GetProperty("label").GetString()!)];

    static string? DefaultLabel(JsonElement s) =>
        s.GetProperty("signatureItems").EnumerateArray().Where(i => i.GetProperty("isDefault").GetBoolean()).Select(i => i.GetProperty("label").GetString()).SingleOrDefault();

    static async Task ManageAsync(AppHost app, params string[] answers)
    {
        foreach (var a in answers) await app.AnswerNextPromptAsync(a);
        await app.CommandAsync("manageSignatures");
    }

    static string Sig(AppHost app, string name) => Path.Combine(app.DataRoot, "signatures", name);

    static async Task<int> StampEditorsAsync(AppHost app) =>
        await (await app.GetPageAsync()).EvaluateAsync<int>("() => document.querySelectorAll('.stampEditor').length");

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-01
    public async Task E_F19_01_the_default_signature_is_inserted_in_one_click_and_the_others_stay_in_the_menu()
    {
        var (app, files) = await OpenAsync("", "b.png", "a.jpg", "c.png");
        using var _f = files;
        await using var _a = app;
        var s = await app.GetStateAsync();
        Assert.Equal(["a", "b", "c"], Labels(s));                                  // by file name, without extension
        Assert.Null(DefaultLabel(s));

        var opens = s.GetProperty("signMenuOpens").GetInt32();
        await app.CommandAsync("signButton");                                      // several signatures, no default: the menu opens
        s = await app.WaitForStateAsync(x => x.GetProperty("signMenuOpens").GetInt32() == opens + 1, "the sign menu opened");
        Assert.Equal(0, S9.Prompts(s, "noSignatures"));
        Assert.Equal(0, await StampEditorsAsync(app));                             // nothing inserted

        await ManageAsync(app, "default 1", "close");
        await S9.WaitSettingsAsync(app.DataRoot, j => j?["defaultSignature"]?.GetValue<string>() == "b.png", "defaultSignature == b.png");
        s = await app.WaitForStateAsync(x => DefaultLabel(x) == "b", "b is the default");
        Assert.Equal("b.png", s.GetProperty("signatureItems").EnumerateArray().Single(i => i.GetProperty("isDefault").GetBoolean()).GetProperty("file").GetString());

        await app.CommandAsync("signButton");                                      // one click: the default signature
        var page = await app.GetPageAsync();
        await page.WaitForSelectorAsync(".stampEditor", new() { State = Microsoft.Playwright.WaitForSelectorState.Attached, Timeout = 20_000 });
        Assert.Equal(1, await StampEditorsAsync(app));
        s = await app.GetStateAsync();
        var served = s.GetProperty("servedRequests").EnumerateArray()
            .Where(r => r.GetProperty("path").GetString()!.StartsWith("/signature/", StringComparison.Ordinal) && r.GetProperty("status").GetInt32() == 200).ToList();
        Assert.NotEmpty(served);
        var fetched = await page.EvaluateAsync<string>("async p => { const b = new Uint8Array(await (await fetch(p)).arrayBuffer()); let s = ''; for (const x of b) s += String.fromCharCode(x); return btoa(s); }",
            served[^1].GetProperty("path").GetString()!);
        Assert.Equal(File.ReadAllBytes(Sig(app, "b.png")), Convert.FromBase64String(fetched));   // the bytes of b.png, not another image
    }

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-02
    public async Task E_F19_02_rename_keeps_the_extension_updates_the_default_and_refuses_bad_names_with_a_message()
    {
        var (app, files) = await OpenAsync("b.png", "b.png", "a.jpg", "c.png");
        using var _f = files;
        await using var _a = app;
        await ManageAsync(app, "rename 1", "Bob", "close");
        var s = await app.WaitForStateAsync(x => Labels(x).SequenceEqual(["a", "Bob", "c"]), "b renamed to Bob");
        Assert.True(File.Exists(Sig(app, "Bob.png")));
        Assert.False(File.Exists(Sig(app, "b.png")));
        await S9.WaitSettingsAsync(app.DataRoot, j => j?["defaultSignature"]?.GetValue<string>() == "Bob.png", "defaultSignature == Bob.png");
        Assert.Equal("Bob", DefaultLabel(s));

        var folder = Directory.GetFiles(Path.Combine(app.DataRoot, "signatures")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        await ManageAsync(app, "rename 0", "bob", "close");                         // a -> bob: the name of Bob.png, any case
        s = await app.WaitForStateAsync(x => S9.Prompts(x, "signatureNameInvalid") == 1, "taken name refused");
        Assert.Contains("already exists", S9.LastPrompt(s, "signatureNameInvalid").GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
        await ManageAsync(app, "rename 0", "CON", "rename 0", "x:y", "rename 0", " x", "close");
        s = await app.WaitForStateAsync(x => S9.Prompts(x, "signatureNameInvalid") == 4, "three more refusals");
        Assert.Equal(folder, Directory.GetFiles(Path.Combine(app.DataRoot, "signatures")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.False(string.IsNullOrWhiteSpace(S9.LastPrompt(s, "signatureNameInvalid").GetProperty("text").GetString()));
    }

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-03
    public async Task E_F19_03_delete_goes_to_the_recycle_bin_after_confirmation_and_a_deleted_default_is_forgotten()
    {
        var (app, files) = await OpenAsync("b.png", "b.png", "a.jpg", "c.png");
        using var _f = files;
        await using var _a = app;
        var aPath = Sig(app, "a.jpg");
        await ManageAsync(app, "delete 0", "Yes", "close");                          // a.jpg: the fake recycling moves it away
        var s = await app.WaitForStateAsync(x => x.GetProperty("recycled").GetArrayLength() == 1, "a.jpg recycled");
        Assert.Equal(aPath, s.GetProperty("recycled")[0].GetString(), ignoreCase: true);
        Assert.False(File.Exists(aPath));
        Assert.Equal(["b", "c"], Labels(s));
        Assert.Equal(1, S9.Prompts(s, "signatureDelete"));

        await ManageAsync(app, "delete 0", "No", "close");                           // b.png, confirmation refused (the dialog is synchronous)
        s = await app.GetStateAsync();
        Assert.Equal(1, s.GetProperty("recycled").GetArrayLength());
        Assert.True(File.Exists(Sig(app, "b.png")));
        Assert.Equal("b.png", S9.Settings(app.DataRoot)!["defaultSignature"]!.GetValue<string>());

        await ManageAsync(app, "delete 0", "Yes", "close");                          // the default signature itself
        await app.WaitForStateAsync(x => x.GetProperty("recycled").GetArrayLength() == 2, "b.png recycled");
        await S9.WaitSettingsAsync(app.DataRoot, j => j != null && !j.ContainsKey("defaultSignature"), "defaultSignature removed");
    }

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-04
    public async Task E_F19_04_a_default_renamed_outside_the_application_falls_back_and_comes_back_with_its_name()
    {
        var (app, files) = await OpenAsync("Bob.png", "Bob.png", "a.png");
        using var _f = files;
        await using var _a = app;
        var s = await app.GetStateAsync();
        Assert.Equal("Bob", DefaultLabel(s));

        File.Move(Sig(app, "Bob.png"), Sig(app, "X.png"));                           // renamed by hand
        s = await app.WaitForStateAsync(x => Labels(x).SequenceEqual(["a", "X"]) && DefaultLabel(x) == null, "no default any more");
        var opens = s.GetProperty("signMenuOpens").GetInt32();
        await app.CommandAsync("signButton");                                        // two signatures, no effective default: the menu
        await app.WaitForStateAsync(x => x.GetProperty("signMenuOpens").GetInt32() == opens + 1, "the sign menu opened");
        Assert.Equal(0, await StampEditorsAsync(app));

        File.Delete(Sig(app, "a.png"));                                              // a single signature: inserted at once
        await app.WaitForStateAsync(x => Labels(x).SequenceEqual(["X"]), "one signature");
        await app.CommandAsync("signButton");
        var page = await app.GetPageAsync();
        await page.WaitForSelectorAsync(".stampEditor", new() { State = Microsoft.Playwright.WaitForSelectorState.Attached, Timeout = 20_000 });
        Assert.Equal("Bob.png", S9.Settings(app.DataRoot)!["defaultSignature"]!.GetValue<string>());   // the key is not erased

        File.Move(Sig(app, "X.png"), Sig(app, "Bob.png"));                           // back: the default again, with a second signature next to it
        File.Copy(S9.MakeOtherSignaturePng(files.Dir, "other.png"), Sig(app, "a.png"));
        s = await app.WaitForStateAsync(x => DefaultLabel(x) == "Bob", "Bob is the default again");
        Assert.Equal(["a", "Bob"], Labels(s));
    }

    // The signature images served to the page, each address once (an address names one file for the whole session).
    static string[] SignatureAddresses(JsonElement s) => [.. s.GetProperty("servedRequests").EnumerateArray()
        .Where(r => r.GetProperty("path").GetString()!.StartsWith("/signature/", StringComparison.Ordinal) && r.GetProperty("status").GetInt32() == 200)
        .Select(r => r.GetProperty("path").GetString()!).Distinct()];

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-06: "Use" in the dialog ("use <i>") inserts the signature selected there, not the default one
    public async Task E_F19_06_use_inserts_the_signature_selected_in_the_dialog()
    {
        var (app, files) = await OpenAsync("a.png", "a.png", "b.png");
        using var _f = files;
        await using var _a = app;
        await ManageAsync(app, "use 1");
        var page = await app.GetPageAsync();
        await page.WaitForSelectorAsync(".stampEditor", new() { State = Microsoft.Playwright.WaitForSelectorState.Attached, Timeout = 20_000 });
        await app.WaitForStateAsync(x => !S9.Tab(x).GetProperty("inserting").GetBoolean(), "inserted"); // a Sign during an insertion is refused
        Assert.Equal(1, await StampEditorsAsync(app));
        Assert.Single(SignatureAddresses(await app.GetStateAsync()));
        Assert.Equal("a.png", S9.Settings(app.DataRoot)!["defaultSignature"]!.GetValue<string>());

        // Told by the address served: another one than the Sign menu's a (signature:0), the same as its b (signature:1).
        await app.CommandAsync("signMenu", new { id = "signature:0" });
        await app.WaitForStateAsync(x => SignatureAddresses(x).Length == 2 && !S9.Tab(x).GetProperty("inserting").GetBoolean(), "a inserted");
        await app.CommandAsync("signMenu", new { id = "signature:1" });
        await app.WaitForStateAsync(x => !S9.Tab(x).GetProperty("inserting").GetBoolean(), "b inserted");
        await page.WaitForFunctionAsync("() => document.querySelectorAll('.stampEditor').length === 3", null, new() { Timeout = 20_000 });
        var s = await app.GetStateAsync();
        Assert.Equal(2, SignatureAddresses(s).Length);
        Assert.Equal(0, S9.Prompts(s, "signatureFailed"));
    }

    [Trait("Req", "F19")]
    [Fact(Timeout = 180_000)] // E-F19-05
    public async Task E_F19_05_the_sign_menu_inserts_the_chosen_signature_ticks_the_default_and_ends_with_add_and_manage()
    {
        var (app, files) = await OpenAsync("a.png", "a.png", "b.png", "c.png");
        using var _f = files;
        await using var _a = app;
        var response = await app.CallAsync(JsonSerializer.Serialize(new { v = 1, cmd = "inspectMenu", id = "sign" }));
        var items = response.GetProperty("menu").GetProperty("items").EnumerateArray().Where(i => !i.GetProperty("separator").GetBoolean()).ToList();
        Assert.Equal(6, items.Count);
        Assert.Equal(["a", "b", "c"], items.Take(3).Select(i => i.GetProperty("text").GetString()!).ToArray());
        Assert.Equal([true, false, false], items.Take(3).Select(i => i.GetProperty("checked").GetBoolean()).ToArray());   // the tick follows the default
        Assert.Contains("Create a signature", items[3].GetProperty("text").GetString()!, StringComparison.Ordinal);   // F32
        Assert.Contains("signature image", items[4].GetProperty("text").GetString()!, StringComparison.OrdinalIgnoreCase);   // "Add a signature image…"
        Assert.Contains("Manage signatures", items[5].GetProperty("text").GetString()!, StringComparison.Ordinal);

        await app.CommandAsync("signMenu", new { id = "signature:1" });             // b: inserted, the default does not change
        var page = await app.GetPageAsync();
        await page.WaitForSelectorAsync(".stampEditor", new() { State = Microsoft.Playwright.WaitForSelectorState.Attached, Timeout = 20_000 });
        Assert.Equal("a.png", S9.Settings(app.DataRoot)!["defaultSignature"]!.GetValue<string>());
        var s = await app.GetStateAsync();
        Assert.Equal("a", DefaultLabel(s));
    }
}
