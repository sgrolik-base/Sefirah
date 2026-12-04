using System.Globalization;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.HubSpot;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Sefirah.Dialogs;

/// <summary>
/// Post-call draft (F10/F11). Shows exactly what would be written (record, direction, duration, technical state, outcome, note);
/// the user picks the outcome and, if several records share the number, the record. Nothing is written to HubSpot until
/// "Zapsat do HubSpotu" is pressed. "Kopírovat pro Compass" only copies text and opens Compass; the user writes it there.
/// </summary>
public sealed partial class CallWriteDialog : ContentDialog
{
    private static readonly CallBusinessOutcome[] Outcomes = Enum.GetValues<CallBusinessOutcome>();

    private readonly CallWriteDraft draft;
    private readonly string? phoneContactName;
    private readonly CallWriteService service;
    private readonly HubSpotCallSink sink;
    private readonly ComboBox targetBox = new() { Header = "Záznam v HubSpotu (asociace)", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox outcomeBox = new() { Header = "Výsledek hovoru (vyberte)", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox noteBox = new() { Header = "Poznámka", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly string? lookupError;
    private readonly bool storeUnreadable;
    private readonly bool compassDirect;
    private bool locked;
    private bool editable;

    private CallWriteDialog(CallWriteDraft draft, string? phoneContactName, CallWriteRecord? existing, bool reconfirm, bool storeUnreadable,
        string? lookupError, CallWriteService service, HubSpotCallSink sink)
    {
        this.draft = draft;
        this.phoneContactName = phoneContactName;
        this.service = service;
        this.sink = sink;
        this.lookupError = lookupError;
        this.storeUnreadable = storeUnreadable;

        XamlRoot = App.MainWindow.Content!.XamlRoot;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        Title = "Výsledek hovoru";
        PrimaryButtonText = "Zapsat do HubSpotu";
        compassDirect = Ioc.Default.GetRequiredService<Sefirah.Services.Integrations.Compass.ICompassSettings>().CompassWriteBackEnabled;
        SecondaryButtonText = compassDirect ? "Zapsat do Compassu…" : "Kopírovat pro Compass";
        CloseButtonText = "Zavřít";
        DefaultButton = ContentDialogButton.Close;

        var ev = draft.Event;
        var details = new StackPanel { Spacing = 2 };
        details.Children.Add(new TextBlock { Text = $"{(ev.Direction == CallDirection.Outgoing ? "Odchozí" : "Příchozí")} hovor: {ev.Number}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        details.Children.Add(new TextBlock { Text = "Začátek: " + ev.StartUtc.ToLocalTime().ToString("d. M. yyyy H:mm", CultureInfo.InvariantCulture) });
        details.Children.Add(new TextBlock { Text = $"Délka: {ev.DurationSeconds} s · technický stav telefonu: {ev.TechnicalState}" });

        targetBox.ItemsSource = draft.Candidates
            .Select(t => $"{t.DisplayName} · {TypeName(t.ObjectType)} {t.ObjectId}{(t == draft.DialContext ? " · z odkazu (neověřeno)" : "")}").ToList();
        targetBox.SelectedIndex = draft.SelectedTarget is { } selected ? IndexOf(draft.Candidates, selected) : -1;
        targetBox.PlaceholderText = draft.Candidates.Count == 0 ? "Žádný záznam nenalezen" : "Vyberte záznam";
        outcomeBox.ItemsSource = Outcomes.Select(CallBusinessOutcomeText.ToCzech).ToList();
        outcomeBox.SelectedIndex = -1; // always chosen by the user, never preset from duration
        outcomeBox.PlaceholderText = "Nevybráno";


        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        panel.Children.Add(details);
        panel.Children.Add(targetBox);
        panel.Children.Add(outcomeBox);
        panel.Children.Add(noteBox);
        panel.Children.Add(status);
        Content = new ScrollViewer { Content = panel };

        PrimaryButtonClick += OnPrimaryClick;
        SecondaryButtonClick += OnSecondaryClick;

        if (storeUnreadable)
        {
            // call-writes.json is corrupt or locked: nothing can be confirmed or sent; the file is left untouched.
            Lock();
            status.Text = "Soubor potvrzených zápisů (call-writes.json) nejde přečíst. Nic se neodešle; text pro Compass lze zkopírovat.";
        }
        else if (existing is not null && !reconfirm)
        {
            // Already confirmed earlier: show what was approved; the button only finishes or reconciles that write.
            var c = existing.Confirmation;
            targetBox.ItemsSource = new List<string> { $"{c.Target.DisplayName} · {TypeName(c.Target.ObjectType)} {c.Target.ObjectId}" };
            targetBox.SelectedIndex = 0;
            outcomeBox.SelectedIndex = Array.IndexOf(Outcomes, c.Outcome);
            noteBox.Text = c.Note;
            Lock();
            ShowState(service.GetEffectiveState(ev.DurableKey));
        }
        else
        {
            editable = true;
            if (existing is not null)
            {
                // HubSpot definitively rejected the earlier confirmation (nothing was created): prefill it for correction.
                var c = existing.Confirmation;
                draft.Outcome = c.Outcome;
                draft.Note = c.Note;
                noteBox.Text = c.Note;
                outcomeBox.SelectedIndex = Array.IndexOf(Outcomes, c.Outcome);
                if (draft.SelectedTarget is null && draft.Candidates.Contains(c.Target))
                {
                    draft.SelectedTarget = c.Target;
                    targetBox.SelectedIndex = IndexOf(draft.Candidates, c.Target);
                }
            }
            targetBox.SelectionChanged += (_, _) => { draft.SelectedTarget = targetBox.SelectedIndex >= 0 ? draft.Candidates[targetBox.SelectedIndex] : null; Refresh(); };
            outcomeBox.SelectionChanged += (_, _) => { draft.Outcome = outcomeBox.SelectedIndex >= 0 ? Outcomes[outcomeBox.SelectedIndex] : null; Refresh(); };
            noteBox.TextChanged += (_, _) => draft.Note = noteBox.Text;
            status.Text = lookupError
                ?? (existing is not null ? "HubSpot předchozí zápis odmítl (nic nevzniklo). Opravte návrh a potvrďte ho znovu." : StateHint());
        }
        Refresh();
    }

    /// <summary>Builds the draft for a call-log row. Looks up matching HubSpot contacts (read-only) only when HubSpot is configured.</summary>
    public static async Task<CallWriteDialog> CreateAsync(string deviceId, CallLog callLog)
    {
        var ev = CallEvent.Create(deviceId, callLog.CallLogId, callLog.CallContact.Address, callLog.IsOutgoing,
            callLog.CallType.ToString(), callLog.TimestampMillis, callLog.DurationSeconds);
        var service = Ioc.Default.GetRequiredService<CallWriteService>();
        var sink = Ioc.Default.GetRequiredService<HubSpotCallSink>();
        CallWriteRecord? existing = null;
        var reconfirm = false;
        var storeUnreadable = false;
        try
        {
            existing = service.Get(ev.DurableKey);
            reconfirm = existing is not null && service.CanReconfirm(ev.DurableKey);
        }
        catch (CallWriteStoreException)
        {
            storeUnreadable = true;
        }

        IReadOnlyList<CrmTarget> matches = [];
        CrmTarget? dialRecord = null;
        string? lookupError = null;
        if (!storeUnreadable && (existing is null || reconfirm) && sink.State == HubSpotConnectionState.Ready)
        {
            try
            {
                var lookup = Ioc.Default.GetRequiredService<HubSpotContactLookup>();
                matches = await lookup.FindByPhoneAsync(ev.Number, CancellationToken.None);
                // F08: the record named by the dial link (unauthenticated) is a candidate only after a read-only GET in the configured portal.
                var contexts = Ioc.Default.GetRequiredService<Sefirah.Services.ContactContextStore>().FindByNumber(ev.Number);
                if (DialContextAdapter.HubSpotRecordFor(contexts) is { } record)
                {
                    try
                    {
                        dialRecord = await lookup.GetRecordAsync(record.PortalId, record.Type, record.ObjectId, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is HubSpotRequestException or HttpRequestException or OperationCanceledException or JsonException)
                    {
                        dialRecord = null; // e.g. missing scope for companies/deals: the link record is simply not offered
                    }
                }
            }
            catch (HubSpotRequestException ex)
            {
                if (ex.StatusCode == 401)
                    sink.MarkCurrentTokenRejected(); // Settings and this dialog then show NeedsReconnect
                lookupError = ex.StatusCode == 401
                    ? "HubSpot odmítl přihlášení. Zadejte nový token v Nastavení → Obecné."
                    : $"Hledání kontaktu v HubSpotu selhalo (HTTP {ex.StatusCode}).";
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                lookupError = "HubSpot teď není dostupný. Zkuste to později.";
            }
        }

        var name = callLog.CallContact.DisplayName;
        var phoneName = string.IsNullOrWhiteSpace(name) || name == callLog.CallContact.Address ? null : name;
        return new CallWriteDialog(DialContextAdapter.CreateDraft(ev, matches, dialRecord), phoneName, existing, reconfirm, storeUnreadable, lookupError, service, sink);
    }

    private async void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // stay open to show the result
        var deferral = args.GetDeferral();
        try
        {
            IsPrimaryButtonEnabled = false;
            status.Text = "Zapisuji…";
            var state = await service.ConfirmAndSendAsync(draft, CancellationToken.None);
            Lock(); // confirmed: what the user approved is no longer editable
            ShowState(state);
            if (state == OutboxState.Failed && editable && service.CanReconfirm(draft.Event.DurableKey))
            {
                Unlock(); // rejected, nothing created: the user may correct the draft and confirm again
                status.Text += " Opravte návrh a potvrďte ho znovu.";
            }
        }
        catch (InvalidOperationException ex)
        {
            status.Text = ex.Message; // incomplete draft or call older than retention; nothing was stored or sent
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallWriteStoreException)
        {
            try
            {
                if (service.Get(draft.Event.DurableKey) is not null)
                    Lock(); // the confirmation was stored; only the queueing failed
            }
            catch (CallWriteStoreException)
            {
                Lock();
            }
            status.Text = "Zápis se nepodařilo uložit (soubor je nedostupný). Zkuste to znovu.";
        }
        catch (Exception ex)
        {
            // Never let an async void handler take the app down; the outbox keeps whatever state was already saved.
            status.Text = "Zápis se nepodařilo dokončit (" + ex.GetType().Name + "). Stav se ověří při dalším pokusu.";
        }
        finally
        {
            Refresh();
            deferral.Complete();
        }
    }

    /// <summary>The user chose "Zapsat do Compassu…" (direct write-back is on): the caller opens <see cref="CompassCallDialog"/> next.</summary>
    public bool OpenCompassRequested { get; private set; }

    private async void OnSecondaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (compassDirect)
        {
            OpenCompassRequested = true; // close this dialog; WinUI shows one ContentDialog at a time
            return;
        }
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            var text = CompassNoteFormatter.Format(new CompassNoteInput(
                draft.SelectedTarget?.DisplayName ?? phoneContactName, null, draft.Event.Direction,
                draft.Event.StartUtc.ToLocalTime(), draft.Event.DurationSeconds, draft.Outcome, draft.Note));
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            await Launcher.LaunchUriAsync(CompassNoteFormatter.GetLink(null));
            status.Text = "Text je ve schránce a Compass se otevírá. Výsledek zapište v Compassu přes Zapsat kontakt (Sefirah do Compassu nic nezapisuje).";
        }
        catch (Exception ex)
        {
            // e.g. COMException while another app holds the clipboard
            status.Text = "Text se nepodařilo zkopírovat (" + ex.GetType().Name + "). Zkuste to znovu.";
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void Refresh()
    {
        if (storeUnreadable)
        {
            IsPrimaryButtonEnabled = false;
            return;
        }
        OutboxState? state;
        try
        {
            state = service.GetEffectiveState(draft.Event.DurableKey);
        }
        catch (CallWriteStoreException)
        {
            IsPrimaryButtonEnabled = false;
            return;
        }
        var finished = locked && state is OutboxState.Done or OutboxState.Failed;
        IsPrimaryButtonEnabled = sink.State == HubSpotConnectionState.Ready && !finished
            && (locked || draft.ValidationError is null);
        // A lookup failure stays visible: "no record found" would be wrong when the search itself failed.
        if (!locked && lookupError is null && sink.State == HubSpotConnectionState.Ready && draft.ValidationError is { } error && status.Text != error)
            status.Text = error;
    }

    private void Lock()
    {
        locked = true;
        targetBox.IsEnabled = false;
        outcomeBox.IsEnabled = false;
        noteBox.IsReadOnly = true;
    }

    private void Unlock()
    {
        locked = false;
        targetBox.IsEnabled = true;
        outcomeBox.IsEnabled = true;
        noteBox.IsReadOnly = false;
    }

    private void ShowState(OutboxState? state) => status.Text = state switch
    {
        OutboxState.Done => "Zapsáno do HubSpotu.",
        OutboxState.Failed => "HubSpot zápis odmítl (např. chybí oprávnění, jiný portál nebo smazaný záznam). Automaticky se znovu neposílá.",
        OutboxState.Unknown or OutboxState.InFlight => "Výsledek odeslání není jistý. Před dalším pokusem se ověří, zda záznam v HubSpotu už existuje – nevznikne duplicita.",
        null => "Zápis není ve frontě (např. ukládání selhalo). Stiskněte Zapsat do HubSpotu znovu.",
        _ => sink.State == HubSpotConnectionState.NeedsReconnect
            ? "HubSpot odmítl přihlášení. Zadejte nový token v Nastavení → Obecné; zápis čeká."
            : "Zápis čeká (HubSpot požádal o zpomalení nebo není připojen). Zkuste to za chvíli znovu."
    };

    private string StateHint() => sink.State switch
    {
        HubSpotConnectionState.NotConfigured => "HubSpot není připojen (Nastavení → Obecné). Text pro Compass lze zkopírovat i tak.",
        HubSpotConnectionState.NeedsReconnect => "HubSpot odmítl přihlášení. Zadejte nový token v Nastavení → Obecné.",
        _ => draft.ValidationError ?? "Zkontrolujte návrh a potvrďte zápis."
    };

    private static string TypeName(CrmObjectType type) => type switch
    {
        CrmObjectType.Contact => "kontakt",
        CrmObjectType.Company => "firma",
        _ => "obchod"
    };

    private static int IndexOf(IReadOnlyList<CrmTarget> list, CrmTarget target)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i] == target)
                return i;
        return -1;
    }
}
