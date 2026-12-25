using System.Globalization;
using VersoPdf.Bridge;
using VersoPdf.Documents;
using VersoPdf.Flatten;
using VersoPdf.Localization;
using VersoPdf.Ocr;
using VersoPdf.Resilience;

namespace VersoPdf.App;

// F27: "Recognise text (OCR)": the pages without text are read by Windows (Ocr\), one after the other, and their text is added unseen (OcrWriter).
// Nothing is loaded or asked of Windows before the first use.
public sealed partial class MainForm
{
    OcrWriter? _ocrWriter;

    OcrWriter OcrText => _ocrWriter ??= new OcrWriter(new QpdfRunner(QpdfExe, QpdfRunner.DefaultTimeout, QpdfRunner.DefaultMemoryLimit), TempRoot);

    // An operation of the tab (F5). A second request while one runs does nothing. Changes not saved: the user may save them first,
    // then the recognition starts (F21 save-first question).
    void AttachOcr(DocumentTab tab) => tab.OcrRequested += (_, _) => BeginInvoke(() =>
    {
        if (!IsOpen(tab) || tab.OcrRunning || tab.SaveFirstAsking) return;
        if (tab.PagesTools?.Reason != "password" && (tab.Changes.Dirty || tab.PagesAltered))
            AskSaveFirst(tab, "saveFirstOcr", Strings.Format(Strings.SaveFirstOcr, DisplayText.Sanitize(tab.Title)), () => StartOcr(tab));
        else
            StartOcr(tab);
    });

    void StartOcr(DocumentTab tab)
    {
        if (!IsOpen(tab) || tab.OcrRunning) return;
        var cancellation = tab.BeginOcr();
        Ui.Run(async () =>
        {
            try
            {
                await RunExclusiveAsync(tab, () => RecogniseAsync(tab, cancellation)).ConfigureAwait(true);
            }
            finally
            {
                tab.EndOcr();
            }
        });
    }

    async Task<bool> RecogniseAsync(DocumentTab tab, CancellationToken cancellation)
    {
        var name = DisplayText.Sanitize(tab.Title);
        if (tab.PagesTools?.Reason == "password")
        {
            OcrRefused("password", Strings.OcrPassword);
            return false;
        }
        if (tab.Changes.Dirty || tab.PagesAltered)
        {
            OcrRefused("unsaved", Strings.OcrSaveFirst);
            return false;
        }
        var (languages, side) = await Task.Run(OcrLanguages, cancellation).ConfigureAwait(true);
        if (!IsOpen(tab)) return false;
        if (languages.Count == 0)
        {
            OcrRefused("noLanguage", Strings.OcrNoLanguage);
            return false;
        }
        if (tab.Signed && !tab.SignedPagesAcknowledged)
        {
            if (!_options.Prompt.ConfirmContinue(this, "signedPages", Strings.Format(Strings.SignedPages, name)) || !IsOpen(tab)) return false;
            tab.AcknowledgeSignedPages();
        }

        var source = tab.Base;
        var pages = tab.NumPages ?? 0;
        var reader = new OcrReader(languages, WindowsOcr.ReadAsync);
        var read = new List<OcrPicture>();
        int withoutText = 0, failed = 0;
        tab.StopTextMode(); // F24: its banner would hide this one; what was typed is applied already
        tab.MarkOcrStart();
        for (var page = 1; page <= pages; page++)
        {
            tab.ShowOcrProgress(page, pages);
            var picture = await tab.RequestOcrPageAsync(page, side, cancellation).ConfigureAwait(true);
            if (!IsOpen(tab) || cancellation.IsCancellationRequested) return false;
            if (picture.Failure == "hasText") continue;
            if (picture.Failure == "unsaved")
            {
                OcrRefused("unsaved", Strings.OcrSaveFirst);
                return false;
            }
            // Reloaded (by the user, or after a crash) or not answering: the rest would fail too.
            if (picture.Failure is "reloaded" or "noDocument" or "busy" or "timeout")
            {
                Log.Write($"ocr stopped at page {page}: {picture.Failure}");
                OcrRefused(picture.Failure, Strings.Format(Strings.OcrFailed, name));
                return false;
            }
            withoutText++;
            if (picture.Grey is not { } grey)
            {
                Log.Write($"ocr: page {page} not drawn");
                failed++;
                continue;
            }
            try
            {
                var reading = await Task.Run(() => reader.ReadAsync(grey, picture.Width, picture.Height, cancellation), cancellation).ConfigureAwait(true);
                if (reading.Page is not null) read.Add(new OcrPicture(page, picture.Width, picture.Height, reading));
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception e) when (e is not OutOfMemoryException) // the engine belongs to Windows: any of its errors costs this page only
            {
                Log.Error($"ocr: page {page}", e);
                failed++;
            }
            if (!IsOpen(tab)) return false;
        }
        if (read.Count == 0)
        {
            if (failed > 0)
                OcrRefused("failed", Strings.Format(Strings.OcrFailed, name));
            else
                _options.Prompt.ShowInfo(this, withoutText == 0 ? "ocrNothing" : "ocrNoWords", Strings.Format(withoutText == 0 ? Strings.OcrNothing : Strings.OcrNoWords, name));
            return false;
        }
        var writer = OcrText;
        OcrWriteResult result;
        try
        {
            result = await Task.Run(() => writer.WriteAsync(source, read, pages, cancellation), cancellation).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        if (!IsOpen(tab) || !ReferenceEquals(source, tab.Base)) return false;
        if (result.Bytes is not { } bytes)
        {
            Log.Write("ocr: " + Log.ForLog(result.Detail ?? ""));
            OcrRefused("failed", Strings.Format(Strings.OcrFailed, name));
            return false;
        }
        // A change reported meanwhile (a form field) would be lost by the reload (F21): asked first.
        if (tab.ModifiedSinceOrder && !_options.Prompt.ConfirmDiscard(this, tab.Title)) return false;
        Log.Write($"ocr: {result.Written.Count} of {pages} pages, {read[0].Reading.Language}");
        tab.ReloadWithOcr(bytes, tab.LastPage ?? 1, OcrSummary(result.Written.Count, failed + read.Count - result.Written.Count, read.FirstOrDefault(r => r.Reading.Missing is not null)?.Reading.Missing));
        if (result.Repaired) tab.ShowRepairedNotice();
        return false;
    }

    // The languages Windows can read, its own first. None when the engine is missing (Windows N, some servers).
    static (IReadOnlyList<string> Languages, int Side) OcrLanguages()
    {
        try
        {
            var own = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var languages = WindowsOcr.Languages().OrderBy(l => l.Split('-')[0].Equals(own, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            return (languages, Math.Min(WindowsOcr.MaxSide(), BridgeValidator.MaxOcrSide));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("ocr: engine of Windows", e);
            return ([], 0);
        }
    }

    internal static string OcrSummary(int written, int notRead, string? missing)
    {
        List<string> parts = [written == 1 ? Strings.OcrUnsavedOne : Strings.Format(Strings.OcrUnsaved, written)];
        if (notRead > 0) parts.Add(Strings.Format(Strings.OcrNotRead, notRead));
        if (missing is not null) parts.Add(Strings.Format(Strings.OcrMissingLanguage, CultureInfo.GetCultureInfo(missing).DisplayName));
        return string.Join(" ", parts);
    }

    // Closing a tab or the window would otherwise wait for every page (F5). Nothing is lost: the document is as it was. False: keep it open.
    bool StopOcrToClose(IReadOnlyList<DocumentTab> tabs)
    {
        foreach (var tab in tabs.Where(t => t.OcrRunning).ToList())
        {
            if (!_options.Prompt.ConfirmContinue(this, "ocrStop", Strings.Format(Strings.OcrStop, DisplayText.Sanitize(tab.Title)), Strings.ButtonStopAndClose)) return false;
            tab.CancelOcr();
        }
        return true;
    }

    void OcrRefused(string code, string text) => _options.Prompt.ShowInfo(this, "ocrRefused", text, code);
}
