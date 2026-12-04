using CommunityToolkit.WinUI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Sefirah.Data.Models;
using Sefirah.Services;
using Sefirah.Utils;
using Sefirah.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace Sefirah.Views;

public sealed partial class CallsPage : Page
{
    public CallsPageViewModel ViewModel { get; }
    private bool suppressZeroClick;

    public CallsPage()
    {
        InitializeComponent();
        ViewModel = Ioc.Default.GetRequiredService<CallsPageViewModel>();
        DataContext = ViewModel;
        Loaded += (_, _) =>
        {
            UpdatePaneLayout();
            HookWindowKeys(true);
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            DialNumberBox.Text = ViewModel.PhoneNumber;
            DialNumberHint.Visibility = string.IsNullOrEmpty(DialNumberBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ViewModel.ExternalDialPrepared += OnExternalDialPrepared;
            OnExternalDialPrepared(this, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            HookWindowKeys(false);
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.ExternalDialPrepared -= OnExternalDialPrepared;
        };
    }

    private void OnExternalDialPrepared(object? sender, EventArgs e)
    {
        if (ViewModel.ConsumeExternalDialPending())
            ShowDialer();
    }

    private const double TwoPaneMinWidth = 900;
    private bool _showDialer;

    private void HookWindowKeys(bool enable)
    {
        if (App.MainWindow.Content is not UIElement root)
            return;

        if (enable)
            root.KeyDown += Window_KeyDown;
        else
            root.KeyDown -= Window_KeyDown;
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdatePaneLayout();

    private void UpdatePaneLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < TwoPaneMinWidth;
        OpenDialerButton.Visibility = narrow && !_showDialer ? Visibility.Visible : Visibility.Collapsed;
        DialerBackButton.Visibility = narrow && _showDialer ? Visibility.Visible : Visibility.Collapsed;

        if (!narrow)
        {
            HistoryColumn.Width = new GridLength(2, GridUnitType.Star);
            DialerColumn.Width = new GridLength(1, GridUnitType.Star);
            HistoryPane.Visibility = Visibility.Visible;
            DialerPane.Visibility = Visibility.Visible;
            return;
        }

        HistoryPane.Visibility = _showDialer ? Visibility.Collapsed : Visibility.Visible;
        DialerPane.Visibility = _showDialer ? Visibility.Visible : Visibility.Collapsed;
        HistoryColumn.Width = _showDialer ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        DialerColumn.Width = _showDialer ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void OpenDialerButton_Click(object sender, RoutedEventArgs e)
    {
        _showDialer = true;
        UpdatePaneLayout();
    }

    private void DialerBackButton_Click(object sender, RoutedEventArgs e)
    {
        _showDialer = false;
        UpdatePaneLayout();
    }

    private void Window_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Text boxes handle their own typing (Enter in the number box dials via QuerySubmitted).
        if (e.OriginalSource is TextBox)
            return;

        if (e.Key is VirtualKey.Back)
        {
            ViewModel.RemoveLastDialDigitCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key is VirtualKey.Enter)
        {
            _ = ViewModel.DialAsync();
            e.Handled = true;
            return;
        }

        if (TryGetDialKey(e.Key, out string? dialKey))
        {
            ViewModel.AppendDialKeyCommand.Execute(dialKey);
            e.Handled = true;
        }
    }

    private static bool TryGetDialKey(VirtualKey key, out string? dialKey)
    {
        var shift = InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);

        dialKey = key switch
        {
            VirtualKey.Number0 or VirtualKey.NumberPad0 => "0",
            VirtualKey.Number1 or VirtualKey.NumberPad1 => "1",
            VirtualKey.Number2 or VirtualKey.NumberPad2 => "2",
            VirtualKey.Number3 or VirtualKey.NumberPad3 => shift ? "#" : "3",
            VirtualKey.Number4 or VirtualKey.NumberPad4 => "4",
            VirtualKey.Number5 or VirtualKey.NumberPad5 => "5",
            VirtualKey.Number6 or VirtualKey.NumberPad6 => "6",
            VirtualKey.Number7 or VirtualKey.NumberPad7 => "7",
            VirtualKey.Number8 or VirtualKey.NumberPad8 => shift ? "*" : "8",
            VirtualKey.Number9 or VirtualKey.NumberPad9 => "9",
            VirtualKey.Multiply => "*",
            VirtualKey.Add => "+",
            // 187 = OEM Equals key (= / + )
            (VirtualKey)187 when shift => "+",
            _ => null
        };

        return dialKey is not null;
    }

    // The number box shows either a number (kept in sync with ViewModel.PhoneNumber)
    // or a name being searched (then PhoneNumber stays empty until a contact is picked).
    private bool updatingNumberFromBox;

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CallsPageViewModel.PhoneNumber) && !updatingNumberFromBox
            && DialNumberBox.Text != ViewModel.PhoneNumber)
        {
            DialNumberBox.Text = ViewModel.PhoneNumber;
        }
    }

    private void SetNumberFromBox(string number)
    {
        updatingNumberFromBox = true;
        ViewModel.PhoneNumber = number;
        updatingNumberFromBox = false;
    }

    private void DialNumberBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        DialNumberHint.Visibility = string.IsNullOrEmpty(sender.Text) ? Visibility.Visible : Visibility.Collapsed;

        if (args.Reason is not AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        highlightedContact = null;
        var text = sender.Text;
        if (text.Any(char.IsLetter))
        {
            // Searching by name.
            SetNumberFromBox(string.Empty);
            sender.ItemsSource = ViewModel.SearchContacts(text);
            return;
        }

        var cleaned = PhoneNumberUtils.CleanDialInput(text);
        SetNumberFromBox(cleaned);
        sender.ItemsSource = cleaned.Length >= 3 ? ViewModel.SearchContacts(cleaned) : null;

        if (cleaned != text)
        {
            sender.Text = cleaned;
            if (sender.FindDescendant<TextBox>() is { } inner)
                inner.SelectionStart = cleaned.Length;
        }
    }

    // Contact highlighted with the arrow keys; it is applied right away (without rewriting the search text).
    private Contact? highlightedContact;

    private void DialNumberBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not Contact contact)
            return;

        highlightedContact = contact;
        updatingNumberFromBox = true;
        ViewModel.ApplyContactToDialer(contact);
        updatingNumberFromBox = false;
    }

    /// <summary>
    /// The contact Enter/Tab should take: the highlighted one, otherwise the first suggestion
    /// when searching by name or by a partial number. A full typed number is dialed as typed.
    /// </summary>
    private Contact? PickSuggestion(AutoSuggestBox box)
    {
        if (highlightedContact is not null)
            return highlightedContact;

        if (box.ItemsSource is not List<Contact> { Count: > 0 } suggestions)
            return null;

        var text = box.Text;
        var digits = PhoneNumberUtils.CleanDialInput(text);
        var isPartialNumber = !text.Any(char.IsLetter) && digits.TrimStart('+').Length < 9;
        return text.Any(char.IsLetter) || isPartialNumber ? suggestions[0] : null;
    }

    private void ApplySuggestion(AutoSuggestBox box, Contact contact)
    {
        box.ItemsSource = null;
        highlightedContact = null;
        ViewModel.ApplyContactToDialer(contact);
        if (box.Text != ViewModel.PhoneNumber)
            box.Text = ViewModel.PhoneNumber;
    }

    private async void DialNumberBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var contact = args.ChosenSuggestion as Contact ?? PickSuggestion(sender);
        if (contact is not null)
        {
            // First Enter fills the contact; the next Enter dials it.
            ApplySuggestion(sender, contact);
            return;
        }

        sender.ItemsSource = null;
        if (!string.IsNullOrEmpty(ViewModel.PhoneNumber))
            await ViewModel.DialAsync();
    }

    private void DialNumberBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not VirtualKey.Tab || sender is not AutoSuggestBox box)
            return;

        if (PickSuggestion(box) is { } contact)
        {
            ApplySuggestion(box, contact);
            e.Handled = true;
        }
    }

    private List<Contact> allContacts = [];

    private void ContactsFlyout_Opening(object? sender, object e)
    {
        allContacts = ViewModel.GetAllContacts();
        ContactsFilterBox.Text = string.Empty;
        ShowContacts(allContacts);
    }

    private void ContactsFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var filter = ContactsFilterBox.Text.Trim();
        ShowContacts(string.IsNullOrEmpty(filter) ? allContacts : ViewModel.SearchContacts(filter, take: 200));
    }

    private void ShowContacts(List<Contact> contacts)
    {
        ContactsList.ItemsSource = contacts;
        NoContactsText.Visibility = contacts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ContactsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not Contact contact)
            return;

        ViewModel.ApplyContactToDialer(contact);
        ContactsFlyout.Hide();
    }

    private void CancelExternalDial_Click(object sender, RoutedEventArgs e) => ViewModel.CancelExternalDial();
    private async void OpenContactInCrm_Click(object sender, RoutedEventArgs e) => await ViewModel.OpenContactInCrmAsync();
    private void ContactContextChoice_SelectionChanged(object sender, SelectionChangedEventArgs e) => ViewModel.ChooseContactContext(ContactContextChoice.SelectedItem as ContactContext);

    private async void DialButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.DialAsync();
    }

    private async void RetryCallingSetupButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RetryCallingSetupAsync();
    }

    private async void EnableBluetoothButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnableBluetoothAsync();
    }

    private void ContactSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason is AutoSuggestionBoxTextChangeReason.UserInput)
        {
            sender.ItemsSource = ViewModel.SearchContacts(sender.Text);
        }
    }

    private void ContactSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is Contact contact)
        {
            ViewModel.ApplyContactToDialer(contact);
        }
        else
        {
            ViewModel.ApplySearchQueryAsNumber(args.QueryText);
        }

        sender.Text = string.Empty;
        sender.ItemsSource = null;
        ShowDialer();
    }

    private void ShowDialer()
    {
        if (ActualWidth < TwoPaneMinWidth)
        {
            _showDialer = true;
            UpdatePaneLayout();
        }
    }

    private void CallLogs_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CallLog callLog)
        {
            ViewModel.ToggleSelectingCallLog(callLog);
        }
    }

    private async void CallLogItemCallButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not CallLog callLog)
        {
            return;
        }
        await ViewModel.DialSelectedCallLogAsync(callLog);
    }

    private bool isOpeningCallWriteDialog;

    private async void CallLogItemWriteButton_Click(object sender, RoutedEventArgs e)
    {
        // One dialog at a time: the contact lookup can take a while and WinUI allows only one open ContentDialog.
        if (isOpeningCallWriteDialog || sender is not Button { Tag: CallLog callLog } button || ViewModel.ActiveDevice is not { } device)
        {
            return;
        }
        isOpeningCallWriteDialog = true;
        button.IsEnabled = false;
        try
        {
            var dialog = await Sefirah.Dialogs.CallWriteDialog.CreateAsync(device.Id, callLog);
            await dialog.ShowAsync();
            if (dialog.OpenCompassRequested)
                await Sefirah.Dialogs.CompassCallDialog.Create(device.Id, callLog).ShowAsync();
        }
        catch (Exception ex)
        {
            // async void: an escaping exception would end the app. Type only; messages may echo personal data.
            Ioc.Default.GetRequiredService<ILogger>().LogWarning("Call write dialog failed ({Error})", ex.GetType().Name);
        }
        finally
        {
            button.IsEnabled = true;
            isOpeningCallWriteDialog = false;
        }
    }

    private void DialZeroButton_Click(object sender, RoutedEventArgs e)
    {
        if (suppressZeroClick)
        {
            suppressZeroClick = false;
            return;
        }

        ViewModel.PhoneNumber += "0";
    }

    private void DialZeroButton_Holding(object sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState is HoldingState.Completed)
        {
            suppressZeroClick = true;
            ViewModel.PhoneNumber += "+";
            e.Handled = true;
        }
    }

    private void DialZeroButton_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        suppressZeroClick = true;
        ViewModel.PhoneNumber += "+";
        e.Handled = true;
    }

    private void RepeatBackspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PhoneNumber.Length == 0)
        {
            return;
        }

        ViewModel.PhoneNumber = ViewModel.PhoneNumber[..^1];
    }
}
