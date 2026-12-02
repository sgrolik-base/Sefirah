// Review fixes for the confirmed HubSpot call write (t5b). Synthetic data only (+420 000 000 xxx, fake portals, fake tokens);
// a fake HTTP layer stands in for HubSpot, no network or CRM is touched.
using System.Text.Json;
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.HubSpot;
using Rig = HubSpotWritebackChecks.Rig;

static class CrmWritebackReviewChecks
{
    private const string Portal = "0000000";
    private const string OtherPortal = "2222222";
    private const string Token = "fake-token-never-logged";

    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-crm-review-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await RunIn(dir, check);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static CallEvent Ev(long id) =>
        CallEvent.Create("devA", id, "+420 000 000 301", isOutgoing: true, technicalState: "Outgoing",
            timestampMillis: 1_800_000_000_000, durationSeconds: 65);

    private static CallWriteDraft Draft(CallEvent ev, string portal = Portal, string note = "Poznámka k hovoru 301")
    {
        var draft = CallWriteDraft.Create(ev, [new CrmTarget(portal, CrmObjectType.Contact, "101", "Jan Test")]);
        draft.Outcome = CallBusinessOutcome.Talked;
        draft.Note = note;
        return draft;
    }

    private static int CreatePosts(Rig rig) => rig.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == HubSpotCallSink.CallsPath);

    private static async Task RunIn(string dir, Action<string, bool> check)
    {
        // --- a call older than an earlier retention purge: refused explicitly, nothing stored or locked ---
        var expired = Rig.Create(dir, "expired");
        await expired.Outbox.PurgeDoneAsync(30); // cutoff = now - 30 d, the synthetic call is older
        var expiredKey = Ev(1).DurableKey;
        var threw = false;
        try
        {
            await expired.Service.ConfirmAndSendAsync(Draft(Ev(1)), default);
        }
        catch (CallWriteExpiredException)
        {
            threw = true;
        }
        check("confirm of a call older than the purge cutoff is refused explicitly", threw);
        check("expired confirm stores no locked confirmation and sends nothing", expired.Store.Get(expiredKey) is null
            && expired.Outbox.Snapshot().Count == 0 && expired.Http.Requests.Count == 0);

        // --- 403 (missing scope) => Failed, then the user edits and confirms again => exactly one more POST ---
        var forbidden = Rig.Create(dir, "403");
        forbidden.Http.NextCreate = HubSpotWritebackChecks.FakeHubSpot.CreateMode.Forbidden;
        var fState = await forbidden.Service.ConfirmAndSendAsync(Draft(Ev(2)), default);
        check("403 on create is Failed", fState == OutboxState.Failed && forbidden.Http.Calls.Count == 0);
        check("failed unsent write can be confirmed again", forbidden.Service.CanReconfirm(Ev(2).DurableKey));
        var postsBefore = CreatePosts(forbidden);
        var retry = await forbidden.Service.ConfirmAndSendAsync(Draft(Ev(2), note: "Opravená poznámka"), default);
        check("re-confirm after 403 sends exactly one POST and is Done", retry == OutboxState.Done
            && CreatePosts(forbidden) == postsBefore + 1 && forbidden.Http.Calls.Count == 1);
        check("re-confirm replaces the stored confirmation", forbidden.Store.Get(Ev(2).DurableKey)?.Confirmation.Note == "Opravená poznámka"
            && forbidden.Http.Calls.Values.Single().Contains("Opravená poznámka"));
        check("a written call can no longer be re-confirmed", !forbidden.Service.CanReconfirm(Ev(2).DurableKey));

        // --- portal mismatch rejected, re-targeted to the token's portal => sent once ---
        var portal = Rig.Create(dir, "portal");
        var pState = await portal.Service.ConfirmAndSendAsync(Draft(Ev(3), portal: OtherPortal), default);
        check("confirmation for another portal sends no request", pState == OutboxState.Failed && portal.Http.Requests.Count == 0);
        var pRetry = await portal.Service.ConfirmAndSendAsync(Draft(Ev(3)), default);
        check("re-targeted confirmation is sent once", pRetry == OutboxState.Done && CreatePosts(portal) == 1);

        // --- the portal comes from the token, not from what the user typed ---
        var http = new HubSpotWritebackChecks.FakeHubSpot();
        http.AccountPortals["fake-token-portal-b"] = OtherPortal;
        http.AccountPortals[Token] = Portal;
        var creds = new HubSpotWritebackChecks.FakeCredentials();
        var mismatch = await HubSpotAccountVerifier.VerifyAndSaveAsync(http, creds, Portal, "fake-token-portal-b", default);
        check("token of another portal than typed is refused", !mismatch.Saved && creds.Value is null);
        var verified = await HubSpotAccountVerifier.VerifyAndSaveAsync(http, creds, "", "fake-token-portal-b", default);
        check("saved portal id is the one HubSpot reports for the token", verified.Saved && creds.Value?.PortalId == OtherPortal
            && http.Requests.All(r => r.Method == HttpMethod.Get && r.Path == "/account-info/v3/details"));
        var badToken = await HubSpotAccountVerifier.VerifyAndSaveAsync(http, creds, "", "fake-token-unknown", default);
        check("unverifiable token is not saved", !badToken.Saved && creds.Value?.AccessToken == "fake-token-portal-b");

        // token switched to portal B while a confirmation for portal A is still queued: no request goes to portal B
        var switched = Rig.Create(dir, "switch");
        switched.Http.NextCreate = HubSpotWritebackChecks.FakeHubSpot.CreateMode.RateLimited;
        await switched.Service.ConfirmAndSendAsync(Draft(Ev(4)), default);
        switched.Clock.AdvanceWithoutTimers(TimeSpan.FromMinutes(1));
        switched.Credentials.Value = new HubSpotCredential(OtherPortal, "fake-token-portal-b");
        var requestsBefore = switched.Http.Requests.Count;
        await switched.Outbox.ProcessAsync(switched.Sink, default);
        check("queued confirmation for portal A sends nothing with a portal B token", switched.Http.Requests.Count == requestsBefore
            && switched.Outbox.Snapshot().Single().State == OutboxState.Failed);

        // --- lookup 401 marks the token rejected (dialog/settings show reconnect, not "no record") ---
        var lookupRig = Rig.Create(dir, "lookup401");
        lookupRig.Sink.MarkCurrentTokenRejected();
        check("lookup 401 switches the sink to NeedsReconnect", lookupRig.Sink.State == HubSpotConnectionState.NeedsReconnect);
        lookupRig.Credentials.Value = new HubSpotCredential(Portal, "fake-token-3");
        check("a new token clears the lookup rejection", lookupRig.Sink.State == HubSpotConnectionState.Ready);

        // --- retention also applies to call-writes.json (numbers, names, notes) ---
        var retention = Rig.Create(dir, "retention");
        await retention.Service.ConfirmAndSendAsync(Draft(Ev(5)), default);
        retention.Clock.AdvanceWithoutTimers(TimeSpan.FromDays(31));
        await retention.Outbox.PurgeDoneAsync(30);
        retention.Service.PurgeConfirmations(30);
        var storeText = File.ReadAllText(Path.Combine(retention.Folder, "call-writes.json"));
        check("purged call keeps no number, name or note", !storeText.Contains("000 000 301") && !storeText.Contains("000000301")
            && !storeText.Contains("hovoru 301") && !storeText.Contains("Jan Test"));
        check("purged call keeps only its remote id as a duplicate guard", retention.Store.Get(Ev(5).DurableKey)?.RemoteCallId == "9001");
        var again = await retention.Service.ConfirmAndSendAsync(Draft(Ev(5)), default);
        check("purged written call is not sent again", again == OutboxState.Done && CreatePosts(retention) == 1);

        // --- a corrupt confirmation file is reported as an error the UI can catch, never overwritten ---
        var corrupt = Rig.Create(dir, "corrupt");
        var corruptPath = Path.Combine(corrupt.Folder, "call-writes.json");
        File.WriteAllText(corruptPath, "{");
        var corruptRig = Rig.Create(dir, "corrupt", corrupt.Http, corrupt.Clock);
        var reported = false;
        try
        {
            corruptRig.Service.Get(Ev(6).DurableKey);
        }
        catch (CallWriteStoreException)
        {
            reported = true;
        }
        check("corrupt confirmation file raises a recoverable store error", reported && File.ReadAllText(corruptPath) == "{");
    }
}
