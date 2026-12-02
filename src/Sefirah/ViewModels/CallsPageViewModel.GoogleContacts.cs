using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.ViewModels;

// "Uložit do Google Contacts" after a call (F12). Draft-and-confirm: nothing is written without the user's click.
public sealed partial class CallsPageViewModel
{
    private IContactsDirectory ContactsDirectory => Ioc.Default.GetRequiredService<IContactsDirectory>();
    private ContactContext? dialContactContext;
    private bool contactsAvailabilitySubscribed;

    /// <summary>Messages of the Google Contacts action, kept apart from <see cref="DialStatus"/> so the call state stays visible.</summary>
    [ObservableProperty]
    public partial string GoogleContactStatus { get; set; } = string.Empty;

    /// <summary>
    /// The CRM dial context (F08) reaches F12 here: set from the context the dialer shows for the dialed number (an accepted
    /// DialRequest or the user's choice), mapped by <see cref="DialContextAdapter.ToGoogleContact"/>. A number typed by hand
    /// without such a context, or a link without a name, has none, so the save action stays hidden for it.
    /// </summary>
    public void SetDialContactContext(ContactContext? context)
    {
        if (!contactsAvailabilitySubscribed)
        {
            ContactsDirectory.AvailabilityChanged += (_, _) => OnPropertyChanged(nameof(CanSaveToGoogleContacts));
            contactsAvailabilitySubscribed = true;
        }
        dialContactContext = context;
        GoogleContactStatus = string.Empty;
        OnPropertyChanged(nameof(CanSaveToGoogleContacts));
    }

    /// <summary>A new dial starts: the previous person's context must not be saved for it.</summary>
    private void ClearDialContactContext()
    {
        if (dialContactContext is null) return;
        SetDialContactContext(null);
    }

    /// <summary>Google context only for the dial context the dialer currently shows for <paramref name="number"/>; otherwise cleared.</summary>
    private void RefreshDialContactContext(string? number)
    {
        var google = contactContextStore.Current is { } current && Sefirah.Utils.PhoneNumberUtils.IsMatch(current.Number, number)
            ? DialContextAdapter.ToGoogleContact(current)
            : null;
        if (google is null) ClearDialContactContext();
        else SetDialContactContext(google);
    }

    public bool CanSaveToGoogleContacts => dialContactContext is not null && ContactsDirectory.IsEnabled && ContactsDirectory.IsConnected;

    [RelayCommand]
    private async Task SaveToGoogleContactsAsync()
    {
        if (dialContactContext is not { } context || App.MainWindow.Content?.XamlRoot is not { } root) return;
        var prepared = await ContactsDirectory.PrepareDraftAsync(context, CancellationToken.None);
        switch (prepared.Status)
        {
            case DraftStatus.ReadyToCreate when prepared.Draft is { } draft:
                var confirm = new ContentDialog
                {
                    Title = "Uložit do Google Contacts?",
                    Content = DraftView(draft),
                    PrimaryButtonText = "Uložit",
                    CloseButtonText = "Zrušit",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    GoogleContactStatus = "Kontakt nebyl uložen.";
                    return;
                }
                await ConfirmGoogleDraftAsync(draft, root);
                break;
            case DraftStatus.MultipleMatches:
                var list = new ListView
                {
                    ItemsSource = prepared.Matches.Select(m => $"{m.DisplayName ?? "(bez jména)"} · {m.ResourceName}").ToList(),
                    SelectionMode = ListViewSelectionMode.Single,
                };
                var choose = new ContentDialog
                {
                    Title = "Číslo má v Google Contacts více kontaktů",
                    Content = list,
                    PrimaryButtonText = "Použít vybraný",
                    CloseButtonText = "Zrušit",
                    XamlRoot = root,
                };
                GoogleContactStatus = await choose.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0
                    ? $"Vybrán existující kontakt {prepared.Matches[list.SelectedIndex].DisplayName}; nic nebylo zapsáno ani sloučeno."
                    : "Žádný kontakt nebyl vybrán; nic nebylo zapsáno.";
                break;
            case DraftStatus.Uncertain:
                await ShowUncertainAsync(root, prepared.PendingKey);
                break;
            default:
                GoogleContactStatus = DescribeDraft(prepared);
                if (prepared.Status == DraftStatus.ReconnectRequired) OnPropertyChanged(nameof(CanSaveToGoogleContacts));
                break;
        }
    }

    /// <summary>Every field that will be written, each as its own label + value (untrusted text cannot fake extra lines).</summary>
    private static StackPanel DraftView(ContactDraft draft)
    {
        var panel = new StackPanel { Spacing = 4 };
        void Row(string label, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            panel.Children.Add(new TextBlock { Text = label, Opacity = 0.7 });
            panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }
        Row("Jméno", draft.DisplayName);
        Row("Firma (organizace)", draft.Company);
        Row("Číslo", draft.E164Number);
        Row("Skupina", draft.GroupName);
        Row("Zdroj", draft.Source);
        Row("Odkaz na zdroj (bez parametrů)", draft.SourceUrl);
        Row("CRM záznam", draft.Crm?.Key);
        panel.Children.Add(new TextBlock
        {
            Text = "Jméno a CRM záznam pocházejí z odkazu, přes který se volalo, a nejsou ověřené. Před uložením je zkontrolujte.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Pro dohledání se ke kontaktu přidá interní pole „{GooglePeopleContactsService.DraftKeyField}“ s náhodným ID.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
        });
        return panel;
    }

    private async Task ConfirmGoogleDraftAsync(ContactDraft draft, XamlRoot root)
    {
        var saved = await ContactsDirectory.ConfirmCreateAsync(draft, CancellationToken.None);
        switch (saved.Status)
        {
            case SaveStatus.Created when saved.ResourceName is { } resourceName:
                var done = new ContentDialog
                {
                    Title = "Uloženo do Google Contacts",
                    Content = $"{draft.DisplayName} ve skupině {draft.GroupName}.",
                    PrimaryButtonText = "Vrátit zpět",
                    CloseButtonText = "OK",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root,
                };
                if (await done.ShowAsync() == ContentDialogResult.Primary)
                {
                    var undo = await ContactsDirectory.UndoAsync(resourceName, CancellationToken.None);
                    GoogleContactStatus = undo.Status == UndoStatus.Deleted ? "Uložení vráceno, kontakt smazán." : $"Vrácení se nezdařilo ({undo.Status}).";
                }
                else GoogleContactStatus = "Kontakt uložen do Google Contacts.";
                break;
            case SaveStatus.Uncertain:
                await ShowUncertainAsync(root, saved.PendingKey);
                break;
            default:
                GoogleContactStatus = saved.Status switch
                {
                    SaveStatus.AlreadyCreated => "Kontakt už byl touto aplikací uložen; nic nového nevzniklo.",
                    SaveStatus.ReconnectRequired => "Připojte znovu Google účet (Nastavení → General).",
                    SaveStatus.RateLimited => "Google dočasně omezil požadavky, zkuste to později. Nic nebylo uloženo.",
                    SaveStatus.Disabled => "Ukládání do Google Contacts je vypnuté.",
                    _ => $"Uložení se nezdařilo ({saved.Code}).",
                };
                if (saved.Status == SaveStatus.ReconnectRequired) OnPropertyChanged(nameof(CanSaveToGoogleContacts));
                break;
        }
    }

    /// <summary>
    /// The release applies only to <paramref name="pendingKey"/>, the ledger entry of the result being shown
    /// (also after an app restart), never to another contact's pending save.
    /// </summary>
    private async Task ShowUncertainAsync(XamlRoot root, string? pendingKey)
    {
        var dialog = new ContentDialog
        {
            Title = "Výsledek uložení není jistý",
            Content = "Spojení s Googlem se přerušilo. Aplikace kontakt znovu neodešle, aby nevznikl duplikát. Zkontrolujte Google Contacts a akci zopakujte.",
            CloseButtonText = "OK",
            XamlRoot = root,
        };
        if (pendingKey is not null) dialog.PrimaryButtonText = "Kontakt tam není, povolit nový pokus";
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && pendingKey is not null)
        {
            try
            {
                ContactsDirectory.ReleaseUncertain(pendingKey);
                GoogleContactStatus = "Nový pokus povolen; uložení vyžaduje opět potvrzení.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                GoogleContactStatus = "Místní evidenci kontaktů nelze zapsat; nový pokus nebyl povolen.";
            }
        }
        else GoogleContactStatus = "Výsledek uložení není jistý; zkontrolujte Google Contacts.";
    }

    private static string DescribeDraft(DraftResult result) => result.Status switch
    {
        DraftStatus.Disabled => "Ukládání do Google Contacts je vypnuté.",
        DraftStatus.MissingContext => "Chybí jméno a zdroj z CRM; ručně zadané číslo se neukládá.",
        DraftStatus.InvalidContext => "Údaje z CRM obsahují neplatné znaky nebo jsou příliš dlouhé; nic nebylo zapsáno.",
        DraftStatus.InvalidNumber => "Číslo nemá mezinárodní předvolbu (+ nebo 00) nebo není platné; nic nebylo zapsáno.",
        DraftStatus.ReconnectRequired => "Připojte znovu Google účet (Nastavení → General).",
        DraftStatus.ExistingMatch => "Kontakt v Google Contacts už existuje; nic nebylo zapsáno.",
        DraftStatus.AlreadyCreatedByApp => "Kontakt už byl touto aplikací uložen; nic nového nevzniklo.",
        DraftStatus.RateLimited => "Google dočasně omezil požadavky, zkuste to později.",
        _ => $"Google Contacts nejsou dostupné ({result.Code}).",
    };
}
