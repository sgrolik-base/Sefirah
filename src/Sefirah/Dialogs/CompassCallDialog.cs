using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.Compass;
using Windows.ApplicationModel.DataTransfer;

namespace Sefirah.Dialogs;

/// <summary>
/// Post-call draft for Compass (Zapsat kontakt, channel = call). Shows exactly the text Compass will store. The user picks the client:
/// one named by a dial link is offered (marked unverified, never preselected), others come from a search the user types. Nothing is
/// sent until "Zapsat do Compassu" is pressed. "Kopírovat text" is the copy-paste fallback.
/// </summary>
public sealed partial class CompassCallDialog : ContentDialog
{
    private static readonly CompassOutcome[] Outcomes = Enum.GetValues<CompassOutcome>();

    private readonly CompassCallDraft draft;
    private readonly CompassCallService service;
    private readonly CompassCallSink sink;
    private readonly bool storeUnreadable;
    private readonly ComboBox clientBox = new() { Header = "Klient v Compassu", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox searchBox = new() { PlaceholderText = "Název, doména nebo IČO klienta", MinWidth = 240 };
    private readonly Button searchButton = new() { Content = "Hledat" };
    private readonly ComboBox outcomeBox = new() { Header = "Výsledek hovoru (vyberte)", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Nevybráno" };
    private readonly TextBox noteBox = new() { Header = "Poznámka", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
    private readonly TextBox stepBox = new() { Header = "Další krok (nepovinné, max. 200 znaků)" };
    private readonly CalendarDatePicker stepDue = new() { Header = "Termín kroku" };
    private readonly ComboBox stepTurn = new() { Header = "Na tahu", ItemsSource = new List<string> { "Já", "Klient" }, SelectedIndex = 0 };
    private readonly TextBlock preview = new() { TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<CompassClient> choices = [];
    private bool locked;
    private bool updating;

    private CompassCallDialog(CompassCallDraft draft, CompassWriteRecord? existing, bool reconfirm, bool storeUnreadable, CompassCallService service, CompassCallSink sink)
    {
        this.draft = draft;
        this.storeUnreadable = storeUnreadable;
        this.service = service;
        this.sink = sink;

        XamlRoot = App.MainWindow.Content!.XamlRoot;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        Title = "Zapsat hovor do Compassu";
        PrimaryButtonText = "Zapsat do Compassu";
        SecondaryButtonText = "Kopírovat text";
        CloseButtonText = "Zavřít";
        DefaultButton = ContentDialogButton.Close;

        var ev = draft.Event;
        var details = new StackPanel { Spacing = 2 };
        details.Children.Add(new TextBlock { Text = $"{(ev.Direction == CallDirection.Outgoing ? "Odchozí" : "Příchozí")} hovor: {ev.Number}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        details.Children.Add(new TextBlock { Text = "Začátek: " + ev.StartUtc.ToLocalTime().ToString("d. M. yyyy H:mm", CultureInfo.InvariantCulture) });

        var search = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        search.Children.Add(searchBox);
        search.Children.Add(searchButton);
        outcomeBox.ItemsSource = Outcomes.Select(CompassOutcomeText.ToCzech).ToList();
        var step = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        step.Children.Add(stepDue);
        step.Children.Add(stepTurn);

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        panel.Children.Add(details);
        panel.Children.Add(search);
        panel.Children.Add(clientBox);
        panel.Children.Add(outcomeBox);
        panel.Children.Add(noteBox);
        panel.Children.Add(stepBox);
        panel.Children.Add(step);
        panel.Children.Add(new TextBlock { Text = "Do Compassu se zapíše přesně tento text (kanál: hovor):", Opacity = 0.7 });
        panel.Children.Add(preview);
        panel.Children.Add(status);
        Content = new ScrollViewer { Content = panel };

        PrimaryButtonClick += OnPrimaryClick;
        SecondaryButtonClick += OnSecondaryClick;
        searchButton.Click += OnSearchClick;
        // Attached in every mode: a locked view can be unlocked for a re-confirmation (see OnPrimaryClick). Programmatic changes
        // (locked view, UpdateChoices, Prefill) are ignored so they never overwrite the draft.
        clientBox.SelectionChanged += (_, _) => { if (locked || updating) return; draft.Select(clientBox.SelectedIndex >= 0 && clientBox.SelectedIndex < choices.Count ? choices[clientBox.SelectedIndex] : null); Refresh(); };
        outcomeBox.SelectionChanged += (_, _) => { if (locked || updating) return; draft.Outcome = outcomeBox.SelectedIndex >= 0 ? Outcomes[outcomeBox.SelectedIndex] : null; Refresh(); };
        noteBox.TextChanged += (_, _) => { if (locked || updating) return; draft.Note = noteBox.Text; Refresh(); };
        stepBox.TextChanged += (_, _) => { if (locked || updating) return; UpdateStep(); Refresh(); };
        stepDue.DateChanged += (_, _) => { if (locked || updating) return; UpdateStep(); Refresh(); };
        stepTurn.SelectionChanged += (_, _) => { if (locked || updating) return; UpdateStep(); Refresh(); };
        UpdateChoices();

        if (existing is not null && !reconfirm)
        {
            var c = existing.Confirmation;
            Lock();
            clientBox.ItemsSource = new List<string> { $"{c.Client.Name} · {c.Client.CompanyId}" };
            clientBox.SelectedIndex = 0;
            outcomeBox.SelectedIndex = Array.IndexOf(Outcomes, c.Outcome);
            noteBox.Text = c.Note;
            stepBox.Text = c.NextStep?.Text ?? string.Empty;
            stepDue.Date = c.NextStep is { } sent ? new DateTimeOffset(sent.Due.ToDateTime(TimeOnly.MinValue)) : null;
            stepTurn.SelectedIndex = c.NextStep?.Turn == CompassTurn.Client ? 1 : 0;
            preview.Text = c.Text;
            ShowState(service.GetEffectiveState(ev.DurableKey));
            Refresh();
            return;
        }

        if (existing is not null)
        {
            Prefill(existing.Confirmation);
            status.Text = "Compass předchozí zápis odmítl" + (existing.RejectReason is { } reason ? $" ({reason})" : "") + ". Opravte návrh a potvrďte ho znovu.";
        }
        Refresh();
    }

    /// <summary>Builds the draft for a call-log row; a client named by a dial link for this number is offered, not preselected.</summary>
    public static CompassCallDialog Create(string deviceId, CallLog callLog)
    {
        var ev = CallEvent.Create(deviceId, callLog.CallLogId, callLog.CallContact.Address, callLog.IsOutgoing,
            callLog.CallType.ToString(), callLog.TimestampMillis, callLog.DurationSeconds);
        var service = Ioc.Default.GetRequiredService<CompassCallService>();
        var contexts = Ioc.Default.GetRequiredService<Sefirah.Services.ContactContextStore>().FindByNumber(ev.Number);
        CompassWriteRecord? existing = null;
        var storeUnreadable = false;
        try
        {
            existing = service.Get(ev.DurableKey);
        }
        catch (CallWriteStoreException)
        {
            storeUnreadable = true; // the dialog offers only the copy fallback; nothing is stored or sent
        }
        var reconfirm = existing is not null && service.CanReconfirm(ev.DurableKey);
        return new CompassCallDialog(CompassCallDraft.Create(ev, DialContextAdapter.CompassClientFor(contexts)), existing, reconfirm, storeUnreadable, service,
            Ioc.Default.GetRequiredService<CompassCallSink>());
    }

    private async void OnSearchClick(object sender, RoutedEventArgs e)
    {
        searchButton.IsEnabled = false;
        try
        {
            status.Text = "Hledám v Compassu…";
            var result = await service.SearchClientsAsync(searchBox.Text ?? string.Empty, CancellationToken.None);
            draft.SetSearchResults(result.Clients);
            UpdateChoices();
            status.Text = result.Status switch
            {
                CompassSearchStatus.Ok when result.Clients.Count == 0 => "Nic nenalezeno. Zkuste jiný název nebo doménu.",
                CompassSearchStatus.Ok => $"Nalezeno {result.Clients.Count}. Vyberte klienta.",
                CompassSearchStatus.Disabled => "Zápis do Compassu je vypnutý (Nastavení → Obecné).",
                CompassSearchStatus.ReconnectRequired => "Compass vyžaduje nové přihlášení (Nastavení → Obecné → Připojit).",
                CompassSearchStatus.RateLimited => "Compass požádal o zpomalení. Zkuste to za chvíli.",
                _ => "Hledání selhalo" + (result.Message is { } m ? $": {m}" : ".")
            };
        }
        catch (Exception ex)
        {
            status.Text = "Hledání selhalo (" + ex.GetType().Name + ").";
        }
        finally
        {
            searchButton.IsEnabled = !locked;
            Refresh();
        }
    }

    private async void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            IsPrimaryButtonEnabled = false;
            status.Text = "Zapisuji…";
            var state = await service.ConfirmAndSendAsync(draft, CancellationToken.None);
            Lock();
            ShowState(state);
            if (state == OutboxState.Failed && service.CanReconfirm(draft.Event.DurableKey))
            {
                Unlock();
                if (service.Get(draft.Event.DurableKey) is { } rejected)
                    Prefill(rejected.Confirmation);
                status.Text += " Opravte návrh a potvrďte ho znovu.";
            }
        }
        catch (CallWriteExpiredException)
        {
            status.Text = "Hovor je starší než nastavená retence historie, do Compassu se nezapíše.";
        }
        catch (InvalidOperationException ex)
        {
            status.Text = ex.Message; // off or incomplete draft: nothing stored or sent
        }
        catch (Exception ex)
        {
            status.Text = "Zápis se nepodařilo dokončit (" + ex.GetType().Name + "). Stav se ověří při dalším pokusu.";
        }
        finally
        {
            Refresh();
            deferral.Complete();
        }
    }

    private void OnSecondaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        try
        {
            var package = new DataPackage();
            package.SetText(preview.Text);
            Clipboard.SetContent(package);
            status.Text = "Text je ve schránce. V Compassu ho vložte do Zapsat kontakt.";
        }
        catch (Exception ex)
        {
            status.Text = "Text se nepodařilo zkopírovat (" + ex.GetType().Name + ").";
        }
    }

    private void UpdateChoices()
    {
        var list = new List<CompassClient>();
        if (draft.DialContextClient is { } dial)
            list.Add(dial);
        list.AddRange(draft.SearchResults.Where(c => c != draft.DialContextClient));
        choices = list;
        // Replacing ItemsSource raises SelectionChanged with index -1; without the guard that would clear the draft's client.
        var wasUpdating = updating;
        updating = true;
        try
        {
            clientBox.ItemsSource = list.Select(c => $"{c.Name} · {c.CompanyId}{(c.Detail is { } d ? " · " + d : "")}").ToList();
            clientBox.SelectedIndex = draft.SelectedClient is { } selected ? list.IndexOf(selected) : -1;
        }
        finally
        {
            updating = wasUpdating;
        }
        clientBox.PlaceholderText = list.Count == 0 ? "Vyhledejte klienta" : "Vyberte klienta";
    }

    /// <summary>Fills the draft and the form from a confirmation Compass rejected, so the user corrects it instead of starting over.</summary>
    private void Prefill(CompassCallConfirmation c)
    {
        updating = true;
        try
        {
            if (c.Client != draft.DialContextClient && !draft.SearchResults.Contains(c.Client))
                draft.SetSearchResults([c.Client, .. draft.SearchResults]);
            draft.Select(c.Client);
            draft.Outcome = c.Outcome;
            draft.Note = c.Note;
            draft.NextStep = c.NextStep;
            UpdateChoices();
            outcomeBox.SelectedIndex = Array.IndexOf(Outcomes, c.Outcome);
            noteBox.Text = c.Note;
            stepBox.Text = c.NextStep?.Text ?? string.Empty;
            stepDue.Date = c.NextStep is { } step ? new DateTimeOffset(step.Due.ToDateTime(TimeOnly.MinValue)) : null;
            stepTurn.SelectedIndex = c.NextStep?.Turn == CompassTurn.Client ? 1 : 0;
        }
        finally
        {
            updating = false;
        }
    }

    private void UpdateStep()
    {
        var text = stepBox.Text?.Trim() ?? string.Empty;
        draft.NextStep = text.Length == 0
            ? null
            : new CompassNextStep(text, stepDue.Date is { } due ? DateOnly.FromDateTime(due.Date) : DateOnly.MinValue,
                stepTurn.SelectedIndex == 1 ? CompassTurn.Client : CompassTurn.Me);
    }

    private void Refresh()
    {
        if (!locked)
            preview.Text = draft.BuildText();
        if (storeUnreadable)
        {
            IsPrimaryButtonEnabled = searchButton.IsEnabled = false;
            status.Text = "Soubor zápisů do Compassu (compass-writes.json) nejde přečíst. Nic se neuloží ani neodešle; text lze zkopírovat.";
            return;
        }
        var finished = locked && service.GetEffectiveState(draft.Event.DurableKey) is OutboxState.Done or OutboxState.Failed;
        var error = draft.GetValidationError(DateOnly.FromDateTime(DateTime.Now));
        IsPrimaryButtonEnabled = sink.State is CompassConnectionState.Ready or CompassConnectionState.NeedsReconnect && !finished && (locked || error is null);
        if (!locked && sink.State is CompassConnectionState.Disabled or CompassConnectionState.NotConnected)
            status.Text = "Compass není zapnutý nebo připojený (Nastavení → Obecné). Text lze zkopírovat.";
        else if (!locked && error is not null && status.Text.Length == 0)
            status.Text = error;
    }

    private void Lock()
    {
        locked = true;
        clientBox.IsEnabled = outcomeBox.IsEnabled = searchButton.IsEnabled = stepTurn.IsEnabled = stepDue.IsEnabled = false;
        noteBox.IsReadOnly = searchBox.IsReadOnly = stepBox.IsReadOnly = true;
    }

    private void Unlock()
    {
        locked = false;
        clientBox.IsEnabled = outcomeBox.IsEnabled = searchButton.IsEnabled = stepTurn.IsEnabled = stepDue.IsEnabled = true;
        noteBox.IsReadOnly = searchBox.IsReadOnly = stepBox.IsReadOnly = false;
    }

    private void ShowState(OutboxState? state) => status.Text = state switch
    {
        OutboxState.Done => "Zapsáno do Compassu jako hovor.",
        OutboxState.Failed => "Compass zápis odmítl" + (service.Get(draft.Event.DurableKey)?.RejectReason is { } r ? $": {r}" : ".") + " Automaticky se znovu neposílá.",
        OutboxState.Unknown or OutboxState.InFlight => "Výsledek odeslání není jistý. Samo se znovu neodešle: do 23 h od prvního pokusu otevřete tento hovor a stiskněte Zapsat do Compassu (stejný klíč, Compass ho nezapíše dvakrát). Potom zkontrolujte historii klienta v Compassu.",
        null => "Zápis není ve frontě. Stiskněte Zapsat do Compassu znovu.",
        _ => sink.State == CompassConnectionState.NeedsReconnect || sink.State == CompassConnectionState.NotConnected
            ? "Compass vyžaduje nové přihlášení (Nastavení → Obecné → Připojit). Zápis čeká; samo se neodešle, po přihlášení otevřete tento hovor a stiskněte Zapsat do Compassu."
            : "Zápis čeká (Compass požádal o zpomalení nebo je přihlášení dočasně nedostupné). Samo se neodešle: za chvíli stiskněte Zapsat do Compassu znovu."
    };
}
