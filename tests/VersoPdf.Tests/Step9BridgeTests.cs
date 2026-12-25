using VersoPdf.Bridge;
using Xunit;

namespace VersoPdf.Tests;

// F21 bridge messages (U-F21-01). Requirements: S1 (closed schemas), F21.
// F21: pagesTools (none, password), pagesBlocked password, pagesPolicyApplied {seq} (PagesPolicyAppliedMessage(int Seq), seq 1..2^31-1).
// Message records assumed (field order as in the bridge contract), all in namespace VersoPdf.Bridge:
//   PagesStateMessage(bool Altered, int Count) ; PagesToolsMessage(string Level, string Reason) ; PagesBlockedMessage(string Reason)
//   PagesGuardMessage(string Reason) ; AnnotateBlockedMessage() ; InsertRequestMessage(int After) ; ExportRequestMessage(int Count)
//   PageOrderReadyMessage(int RequestId, int Count) ; PageOrderWrittenMessage(int RequestId) ; PageOrderFailedMessage(int RequestId, string Reason)
// The host registers the request it sent (pageOrderRequest) with BeginRequest(id), exactly like saveRequest: pageOrderReady only for the
// request in flight, pageOrderWritten only after pageOrderReady, pageOrderFailed any time during the request, each once.
public class BridgeStep9Tests
{
    const string Origin = "https://versopdf-1.invalid";
    const string Source = Origin + "/pdfjs/web/viewer.html?file=/doc/1";
    const string Fp = "0123456789abcdef0123456789abcdef";

    static BridgeValidator Loaded(int numPages = 3)
    {
        var v = new BridgeValidator(Origin);
        Assert.True(v.Validate("{\"v\":1,\"type\":\"ready\",\"pdfjsVersion\":\"6.5.438\"}", Source).Accepted);
        Assert.True(v.Validate($"{{\"v\":1,\"type\":\"loaded\",\"numPages\":{numPages},\"fingerprint\":\"{Fp}\"}}", Source).Accepted);
        return v;
    }

    static string Msg(string type, string fields = "") => "{\"v\":1,\"type\":\"" + type + "\"" + (fields.Length > 0 ? "," + fields : "") + "}";
    static string PagesState(string altered, string count) => Msg("pagesState", $"\"altered\":{altered},\"count\":{count}");
    static string PagesTools(string level, string reason) => Msg("pagesTools", $"\"level\":\"{level}\",\"reason\":\"{reason}\"");
    static string PageOrderReady(string id, string count) => Msg("pageOrderReady", $"\"requestId\":{id},\"count\":{count}");
    static string PageOrderWritten(string id) => Msg("pageOrderWritten", $"\"requestId\":{id}");
    static string PageOrderFailed(string id, string reason) => Msg("pageOrderFailed", $"\"requestId\":{id},\"reason\":\"{reason}\"");

    [Trait("Req", "S1")]
    [Fact] // U-F21-01: every message with its exact fields is accepted after loaded, and gives the right object
    public void U_F21_01_valid_messages_give_the_right_objects()
    {
        var v = Loaded();
        Assert.Equal(new PagesStateMessage(false, 3), v.Validate(PagesState("false", "3"), Source).Message);
        Assert.Equal(new PagesStateMessage(true, 100_000), v.Validate(PagesState("true", "100000"), Source).Message);
        Assert.Equal(new PagesToolsMessage("full", "none"), v.Validate(PagesTools("full", "none"), Source).Message);
        Assert.Equal(new PagesToolsMessage("select", "annotated"), v.Validate(PagesTools("select", "annotated"), Source).Message);
        Assert.Equal(new PagesToolsMessage("none", "checking"), v.Validate(PagesTools("none", "checking"), Source).Message);
        Assert.Equal(new PagesToolsMessage("none", "unsaved"), v.Validate(PagesTools("none", "unsaved"), Source).Message);
        Assert.Equal(new PagesToolsMessage("none", "password"), v.Validate(PagesTools("none", "password"), Source).Message);   // F21
        Assert.Equal(new PagesPolicyAppliedMessage(1), v.Validate(Msg("pagesPolicyApplied", "\"seq\":1"), Source).Message);     // F21
        Assert.Equal(new PagesPolicyAppliedMessage(2147483647), v.Validate(Msg("pagesPolicyApplied", "\"seq\":2147483647"), Source).Message);
        foreach (var reason in new[] { "checking", "annotated", "unsaved", "password" })
            Assert.Equal(new PagesBlockedMessage(reason), v.Validate(Msg("pagesBlocked", $"\"reason\":\"{reason}\""), Source).Message);
        Assert.Equal(new PagesGuardMessage("signed"), v.Validate(Msg("pagesGuard", "\"reason\":\"signed\""), Source).Message);
        Assert.IsType<AnnotateBlockedMessage>(v.Validate(Msg("annotateBlocked"), Source).Message);
        Assert.Equal(new InsertRequestMessage(1), v.Validate(Msg("insertRequest", "\"after\":1"), Source).Message);
        Assert.Equal(new InsertRequestMessage(3), v.Validate(Msg("insertRequest", "\"after\":3"), Source).Message);
        Assert.Equal(new ExportRequestMessage(2), v.Validate(Msg("exportRequest", "\"count\":2"), Source).Message);
    }

    [Trait("Req", "S1")]
    [Theory] // U-F21-01: not before ready, not before loaded
    [InlineData("pagesState", "\"altered\":false,\"count\":3")]
    [InlineData("pagesTools", "\"level\":\"full\",\"reason\":\"none\"")]
    [InlineData("pagesBlocked", "\"reason\":\"annotated\"")]
    [InlineData("pagesGuard", "\"reason\":\"signed\"")]
    [InlineData("annotateBlocked", "")]
    [InlineData("insertRequest", "\"after\":1")]
    [InlineData("exportRequest", "\"count\":1")]
    [InlineData("pagesPolicyApplied", "\"seq\":1")]
    public void U_F21_01_messages_are_refused_before_ready_and_before_loaded(string type, string fields)
    {
        var fresh = new BridgeValidator(Origin);
        Assert.False(fresh.Validate(Msg(type, fields), Source).Accepted);                    // before ready
        Assert.True(fresh.Validate("{\"v\":1,\"type\":\"ready\",\"pdfjsVersion\":\"6.5.438\"}", Source).Accepted);
        Assert.False(fresh.Validate(Msg(type, fields), Source).Accepted);                    // ready but not loaded
        Assert.True(fresh.Validate($"{{\"v\":1,\"type\":\"loaded\",\"numPages\":3,\"fingerprint\":\"{Fp}\"}}", Source).Accepted);
        Assert.True(fresh.Validate(Msg(type, fields), Source).Accepted);
    }

    [Trait("Req", "S1")]
    [Theory] // U-F21-01: an extra field (above all a path or a name) closes the schema
    [InlineData("pagesState", "\"altered\":false,\"count\":3", "path")]
    [InlineData("pagesState", "\"altered\":false,\"count\":3", "pages")]
    [InlineData("pagesTools", "\"level\":\"full\",\"reason\":\"none\"", "name")]
    [InlineData("pagesBlocked", "\"reason\":\"annotated\"", "path")]
    [InlineData("pagesPolicyApplied", "\"seq\":1", "path")]
    [InlineData("pagesGuard", "\"reason\":\"signed\"", "name")]
    [InlineData("annotateBlocked", "", "path")]
    [InlineData("insertRequest", "\"after\":1", "path")]
    [InlineData("insertRequest", "\"after\":1", "pages")]
    [InlineData("exportRequest", "\"count\":1", "path")]
    [InlineData("exportRequest", "\"count\":1", "pages")]
    public void U_F21_01_an_extra_field_is_refused(string type, string fields, string extra)
    {
        var v = Loaded();
        var json = Msg(type, (fields.Length > 0 ? fields + "," : "") + $"\"{extra}\":\"C:\\\\Users\\\\x\\\\a.pdf\"");
        Assert.False(v.Validate(json, Source).Accepted);
        Assert.True(v.Validate(Msg(type, fields), Source).Accepted);                         // the same message without it is fine
    }

    [Trait("Req", "S1")]
    [Theory] // U-F21-01: missing field, wrong type, out of range
    [InlineData("pagesState", "\"altered\":false")]
    [InlineData("pagesState", "\"altered\":\"true\",\"count\":3")]
    [InlineData("pagesState", "\"altered\":1,\"count\":3")]
    [InlineData("pagesState", "\"altered\":false,\"count\":0")]
    [InlineData("pagesState", "\"altered\":false,\"count\":100001")]
    [InlineData("pagesState", "\"altered\":false,\"count\":3.0")]
    [InlineData("pagesState", "\"altered\":false,\"count\":\"3\"")]
    [InlineData("pagesTools", "\"level\":\"full\"")]
    [InlineData("pagesTools", "\"level\":\"all\",\"reason\":\"none\"")]
    [InlineData("pagesTools", "\"level\":\"full\",\"reason\":\"other\"")]
    [InlineData("pagesBlocked", "\"reason\":\"none\"")]
    [InlineData("pagesPolicyApplied", "\"seq\":0")]
    [InlineData("pagesPolicyApplied", "\"seq\":-1")]
    [InlineData("pagesPolicyApplied", "\"seq\":2147483648")]
    [InlineData("pagesPolicyApplied", "\"seq\":\"1\"")]
    [InlineData("pagesPolicyApplied", "\"seq\":1.5")]
    [InlineData("pagesPolicyApplied", "")]
    [InlineData("pagesBlocked", "\"reason\":\"signed\"")]
    [InlineData("pagesGuard", "\"reason\":\"annotated\"")]
    [InlineData("pagesGuard", "\"reason\":\"\"")]
    [InlineData("insertRequest", "\"after\":0")]
    [InlineData("insertRequest", "\"after\":-1")]
    [InlineData("insertRequest", "\"after\":4")]                                              // beyond the 3 pages of the document
    [InlineData("insertRequest", "\"after\":\"1\"")]
    [InlineData("insertRequest", "\"after\":1.5")]
    [InlineData("insertRequest", "")]
    [InlineData("exportRequest", "\"count\":0")]
    [InlineData("exportRequest", "\"count\":4")]
    [InlineData("exportRequest", "\"count\":true")]
    public void U_F21_01_out_of_schema_values_are_refused(string type, string fields) =>
        Assert.False(Loaded().Validate(Msg(type, fields), Source).Accepted);

    [Trait("Req", "S1")]
    [Theory] // U-F21-01: only the four permitted (level, reason) pairs
    [InlineData("full", "annotated")]
    [InlineData("full", "checking")]
    [InlineData("full", "unsaved")]
    [InlineData("select", "none")]
    [InlineData("select", "checking")]
    [InlineData("select", "unsaved")]
    [InlineData("none", "none")]
    [InlineData("none", "annotated")]
    [InlineData("full", "password")]
    [InlineData("select", "password")]
    public void U_F21_01_a_forbidden_level_reason_pair_is_refused(string level, string reason) =>
        Assert.False(Loaded().Validate(PagesTools(level, reason), Source).Accepted);

    [Trait("Req", "F21")]
    [Fact] // U-F21-01: insertRequest.after and exportRequest.count are bounded by the page count last reported
    public void U_F21_01_insert_and_export_are_bounded_by_the_current_page_count()
    {
        var v = Loaded(numPages: 3);
        Assert.False(v.Validate(Msg("insertRequest", "\"after\":6"), Source).Accepted);
        Assert.True(v.Validate(PagesState("true", "6"), Source).Accepted);
        Assert.True(v.Validate(Msg("insertRequest", "\"after\":6"), Source).Accepted);
        Assert.True(v.Validate(Msg("exportRequest", "\"count\":6"), Source).Accepted);
        Assert.False(v.Validate(Msg("exportRequest", "\"count\":7"), Source).Accepted);
        Assert.True(v.Validate(PagesState("true", "2"), Source).Accepted);                   // pages deleted: the bound follows
        Assert.False(v.Validate(Msg("insertRequest", "\"after\":3"), Source).Accepted);
        Assert.True(v.Validate(Msg("insertRequest", "\"after\":2"), Source).Accepted);
    }

    [Trait("Req", "F21")]
    [Fact] // U-F21-01: the page-order exchange follows the request in flight, in order, once
    public void U_F21_01_pageOrderReady_needs_the_request_in_flight_and_pageOrderWritten_needs_pageOrderReady()
    {
        var v = Loaded();
        Assert.False(v.Validate(PageOrderReady("1", "3"), Source).Accepted);                // no request in flight
        v.BeginRequest(7);
        Assert.False(v.Validate(PageOrderWritten("7"), Source).Accepted);                   // before pageOrderReady
        Assert.False(v.Validate(PageOrderReady("8", "3"), Source).Accepted);                // another request id
        Assert.Equal(new PageOrderReadyMessage(7, 3), v.Validate(PageOrderReady("7", "3"), Source).Message);
        Assert.False(v.Validate(PageOrderReady("7", "3"), Source).Accepted);                // second pageOrderReady
        Assert.Equal(new PageOrderWrittenMessage(7), v.Validate(PageOrderWritten("7"), Source).Message);
        Assert.False(v.Validate(PageOrderWritten("7"), Source).Accepted);                   // already finished
        Assert.False(v.Validate(PageOrderReady("7", "3"), Source).Accepted);
    }

    [Trait("Req", "F21")]
    [Theory] // U-F21-01: count 1..MaxPages
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("100000", true)]
    [InlineData("100001", false)]
    [InlineData("-3", false)]
    public void U_F21_01_pageOrderReady_count_is_bounded(string count, bool accepted)
    {
        var v = Loaded();
        v.BeginRequest(5);
        Assert.Equal(accepted, v.Validate(PageOrderReady("5", count), Source).Accepted);
    }

    [Trait("Req", "F21")]
    [Fact] // U-F21-01: the answer of another tab never counts
    public void U_F21_01_a_request_of_another_tab_is_refused()
    {
        var tab1 = Loaded();
        var tab2 = Loaded();
        tab1.BeginRequest(9);
        Assert.False(tab2.Validate(PageOrderReady("9", "3"), Source).Accepted);
        Assert.True(tab1.Validate(PageOrderReady("9", "3"), Source).Accepted);
    }

    [Trait("Req", "F21")]
    [Fact] // U-F21-01: pageOrderFailed closes the request in flight, with a closed reason
    public void U_F21_01_pageOrderFailed_is_accepted_for_the_request_in_flight_only_and_closes_it()
    {
        var v = Loaded();
        Assert.False(v.Validate(PageOrderFailed("5", "notAltered"), Source).Accepted);
        v.BeginRequest(5);
        Assert.False(v.Validate(PageOrderFailed("6", "notAltered"), Source).Accepted);
        Assert.False(v.Validate(PageOrderFailed("5", "other"), Source).Accepted);
        Assert.False(v.Validate(PageOrderFailed("5", "tooLarge"), Source).Accepted);          // a save reason, not a page-order one
        Assert.Equal(new PageOrderFailedMessage(5, "annotations"), v.Validate(PageOrderFailed("5", "annotations"), Source).Message);
        Assert.False(v.Validate(PageOrderFailed("5", "annotations"), Source).Accepted);
        Assert.False(v.Validate(PageOrderReady("5", "3"), Source).Accepted);
    }

    [Trait("Req", "F21")]
    [Theory] // U-F21-01: the four failure reasons
    [InlineData("notAltered")]
    [InlineData("annotations")]
    [InlineData("noSelection")]
    [InlineData("pdfjsError")]
    public void U_F21_01_every_pageOrderFailed_reason_is_accepted_in_both_phases(string reason)
    {
        var v = Loaded();
        v.BeginRequest(1);
        Assert.True(v.Validate(PageOrderFailed("1", reason), Source).Accepted);
        v.BeginRequest(2);
        Assert.True(v.Validate(PageOrderReady("2", "3"), Source).Accepted);                  // failure after the buffer was announced
        Assert.True(v.Validate(PageOrderFailed("2", reason), Source).Accepted);
    }

    [Trait("Req", "S1")]
    [Fact] // the 4 KiB bound and the origin check still apply to the new messages
    public void U_F21_01_the_common_rules_still_apply()
    {
        var v = Loaded();
        Assert.False(v.Validate(Msg("pagesGuard", "\"reason\":\"signed\"") + new string(' ', 5000), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesGuard", "\"reason\":\"signed\""), "https://versopdf-2.invalid/pdfjs/web/viewer.html").Accepted);
        Assert.False(v.Validate("{\"v\":2,\"type\":\"annotateBlocked\"}", Source).Accepted);
    }

    [Trait("Req", "S1")]
    [Fact] // U-F21-13: saveFirst {action: pages | annotate} after loaded only; any other action or an extra field is refused
    public void U_F21_13_save_first_has_two_actions_and_a_closed_schema()
    {
        var v = Loaded();
        Assert.Equal(new SaveFirstMessage("pages"), v.Validate(Msg("saveFirst", "\"action\":\"pages\""), Source).Message);
        Assert.Equal(new SaveFirstMessage("annotate"), v.Validate(Msg("saveFirst", "\"action\":\"annotate\""), Source).Message);
        Assert.False(v.Validate(Msg("saveFirst", "\"action\":\"text\""), Source).Accepted);
        Assert.False(v.Validate(Msg("saveFirst", "\"action\":1"), Source).Accepted);
        Assert.False(v.Validate(Msg("saveFirst"), Source).Accepted);
        Assert.False(v.Validate(Msg("saveFirst", "\"action\":\"pages\",\"path\":\"C:\\\\x\""), Source).Accepted);
        var fresh = new BridgeValidator(Origin);
        Assert.True(fresh.Validate("{\"v\":1,\"type\":\"ready\",\"pdfjsVersion\":\"6.5.438\"}", Source).Accepted);
        Assert.False(fresh.Validate(Msg("saveFirst", "\"action\":\"pages\""), Source).Accepted); // ready but not loaded
    }

    [Trait("Req", "S1")]
    [Fact] // U-F21-14: pagesMenu {x, y}, integers from 0 to 32767, after loaded only; anything else is refused
    public void U_F21_14_the_pages_menu_message_is_a_point_and_nothing_else()
    {
        var v = Loaded();
        Assert.Equal(new PagesMenuMessage(120, 340), v.Validate(Msg("pagesMenu", "\"x\":120,\"y\":340"), Source).Message);
        Assert.Equal(new PagesMenuMessage(0, 32767), v.Validate(Msg("pagesMenu", "\"x\":0,\"y\":32767"), Source).Message);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":-1,\"y\":10"), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":10,\"y\":32768"), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":1.5,\"y\":10"), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":\"1\",\"y\":10"), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":10"), Source).Accepted);
        Assert.False(v.Validate(Msg("pagesMenu", "\"x\":10,\"y\":10,\"command\":\"delete\""), Source).Accepted);
        var fresh = new BridgeValidator(Origin);
        Assert.True(fresh.Validate("{\"v\":1,\"type\":\"ready\",\"pdfjsVersion\":\"6.5.438\"}", Source).Accepted);
        Assert.False(fresh.Validate(Msg("pagesMenu", "\"x\":10,\"y\":10"), Source).Accepted); // ready but not loaded
    }

    [Trait("Req", "S1")]
    [Fact] // U-F21-15: pagesMenuDismiss has no field, after loaded only
    public void U_F21_15_closing_the_pages_menu_carries_nothing()
    {
        var v = Loaded();
        Assert.Equal(new PagesMenuDismissMessage(), v.Validate(Msg("pagesMenuDismiss"), Source).Message);
        Assert.False(v.Validate(Msg("pagesMenuDismiss", "\"x\":1"), Source).Accepted);
        var fresh = new BridgeValidator(Origin);
        Assert.True(fresh.Validate("{\"v\":1,\"type\":\"ready\",\"pdfjsVersion\":\"6.5.438\"}", Source).Accepted);
        Assert.False(fresh.Validate(Msg("pagesMenuDismiss"), Source).Accepted); // ready but not loaded
    }
}
