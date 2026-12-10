using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Molly.Views;

public sealed partial class ModIoApiKeyDialog : ContentDialog
{
    private readonly Func<string, CancellationToken, Task> _connect;
    private CancellationTokenSource? _connection;
    private bool _dismissed;

    public ModIoApiKeyDialog(Func<string, CancellationToken, Task> connect)
    {
        ArgumentNullException.ThrowIfNull(connect);
        _connect = connect;
        InitializeComponent();
    }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _dismissed = false;
        ConnectionStatus.Visibility = Visibility.Collapsed;
        ApiKeyInput.Focus(FocusState.Programmatic);
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs args)
    {
        if (_connection is null && ConnectionStatus is not null) ConnectionStatus.Visibility = Visibility.Collapsed;
        IsPrimaryButtonEnabled = _connection is null && sender is PasswordBox input && !string.IsNullOrWhiteSpace(input.Password);
    }

    private async void OnConnect(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_connection is not null || string.IsNullOrWhiteSpace(ApiKeyInput.Password)) return;

        var deferral = args.GetDeferral();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _connection = cancellation;
        try
        {
            ApiKeyInput.IsEnabled = false;
            IsPrimaryButtonEnabled = false;
            SetStatus("Connecting to mod.io…", isError: false);
            await _connect(ApiKeyInput.Password, cancellation.Token).WaitAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            args.Cancel = _dismissed;
        }
        catch (Exception exception)
        {
            if (!_dismissed) SetStatus(GetErrorMessage(exception), isError: true);
        }
        finally
        {
            _connection = null;
            ApiKeyInput.IsEnabled = true;
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(ApiKeyInput.Password);
            if (args.Cancel && !_dismissed) ApiKeyInput.Focus(FocusState.Programmatic);
            deferral.Complete();
        }
    }

    private void OnCancel(ContentDialog sender, ContentDialogButtonClickEventArgs args) => CancelConnection();

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => CancelConnection();

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ApiKeyInput.Password = string.Empty;
    }

    private void CancelConnection()
    {
        _dismissed = true;
        _connection?.Cancel();
    }

    private void SetStatus(string message, bool isError)
    {
        ConnectionStatus.Style = (Style)Application.Current.Resources[isError ? "ErrorTextStyle" : "SecondaryTextStyle"];
        ConnectionStatus.Text = message;
        ConnectionStatus.Visibility = Visibility.Visible;
    }

    private static string GetErrorMessage(Exception exception) => exception switch
    {
        ArgumentException => "Paste the API key from your mod.io account without spaces or a label.",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } =>
            "mod.io rejected this API key. Copy your current key from mod.io and try again.",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
            "mod.io denied access to the Deep Rock Galactic catalog. Check your API access or try a different key.",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            "mod.io is receiving too many requests. Wait a moment and try again.",
        HttpRequestException => "Molly couldn’t reach mod.io. Check your connection and try again.",
        OperationCanceledException => "Connecting to mod.io timed out after 15 seconds. Try again.",
        _ => "Molly couldn’t complete the connection. Try again.",
    };
}
