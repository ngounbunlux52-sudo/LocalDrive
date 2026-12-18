using System.Windows;
using System.Windows.Controls;
using LocalDrive.App.ViewModels;

namespace LocalDrive.App.Views;

public partial class AddAccountView : UserControl
{
    private AddAccountViewModel? _subscribedVm;
    private bool _isSyncingSecret;

    public AddAccountView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncSecretBoxFromViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.SecretFieldSyncRequested -= OnSecretSyncRequested;
        }

        _subscribedVm = e.NewValue as AddAccountViewModel;
        if (_subscribedVm is not null)
        {
            _subscribedVm.SecretFieldSyncRequested += OnSecretSyncRequested;
            SyncSecretBoxFromViewModel();
        }
    }

    private void OnSecretSyncRequested(object? sender, string newSecret)
    {
        Dispatcher.InvokeAsync(() => SetSecretBoxPassword(newSecret));
    }

    private void SyncSecretBoxFromViewModel()
    {
        if (_subscribedVm is not null)
        {
            SetSecretBoxPassword(_subscribedVm.CustomClientSecret);
        }
    }

    private void SetSecretBoxPassword(string secret)
    {
        if (OAuthSecretBox.Password == secret) return;
        _isSyncingSecret = true;
        try
        {
            OAuthSecretBox.Password = secret ?? string.Empty;
        }
        finally
        {
            _isSyncingSecret = false;
        }
    }

    private void OAuthSecretBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingSecret) return;
        if (DataContext is AddAccountViewModel vm && sender is PasswordBox pb)
        {
            vm.CustomClientSecret = pb.Password;
        }
    }

    private void DynamicSecretBox_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox pb && pb.DataContext is DynamicOptionInput input && pb.Password != input.Value)
        {
            pb.Password = input.Value ?? string.Empty;
        }
    }

    private void DynamicSecretBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox pb && pb.DataContext is DynamicOptionInput input && input.Value != pb.Password)
        {
            input.Value = pb.Password;
        }
    }
}
