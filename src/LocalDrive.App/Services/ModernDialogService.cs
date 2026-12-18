using System.Windows.Input;
using LocalDrive.App.ViewModels;

namespace LocalDrive.App.Services;

public sealed class ModernDialogService : ObservableObject
{
    private bool _isOpen;
    private string _title = string.Empty;
    private string _message = string.Empty;
    private string _confirmButtonText = "Confirm";
    private string _cancelButtonText = "Cancel";
    private bool _isDangerousAction;
    private bool _showCancelButton = true;
    private bool _isTextInputMode;
    private string _inputText = string.Empty;
    private string _inputPlaceholder = string.Empty;

    private TaskCompletionSource<bool>? _confirmTcs;
    private TaskCompletionSource<string?>? _inputTcs;

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public string ConfirmButtonText
    {
        get => _confirmButtonText;
        private set => SetProperty(ref _confirmButtonText, value);
    }

    public string CancelButtonText
    {
        get => _cancelButtonText;
        private set => SetProperty(ref _cancelButtonText, value);
    }

    public bool IsDangerousAction
    {
        get => _isDangerousAction;
        private set => SetProperty(ref _isDangerousAction, value);
    }

    public bool ShowCancelButton
    {
        get => _showCancelButton;
        private set => SetProperty(ref _showCancelButton, value);
    }

    public bool IsTextInputMode
    {
        get => _isTextInputMode;
        private set => SetProperty(ref _isTextInputMode, value);
    }

    public string InputText
    {
        get => _inputText;
        set => SetProperty(ref _inputText, value);
    }

    public string InputPlaceholder
    {
        get => _inputPlaceholder;
        private set => SetProperty(ref _inputPlaceholder, value);
    }

    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }

    public ModernDialogService()
    {
        ConfirmCommand = new RelayCommand(OnConfirm);
        CancelCommand = new RelayCommand(OnCancel);
    }

    public Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = "Confirm",
        string cancelText = "Cancel",
        bool isDangerous = false)
    {
        _confirmTcs?.TrySetResult(false);
        _inputTcs?.TrySetResult(null);

        Title = title;
        Message = message;
        ConfirmButtonText = confirmText;
        CancelButtonText = cancelText;
        IsDangerousAction = isDangerous;
        ShowCancelButton = true;
        IsTextInputMode = false;
        _confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsOpen = true;
        return _confirmTcs.Task;
    }

    public Task ShowAlertAsync(string title, string message, string buttonText = "OK")
    {
        _confirmTcs?.TrySetResult(false);
        _inputTcs?.TrySetResult(null);

        Title = title;
        Message = message;
        ConfirmButtonText = buttonText;
        IsDangerousAction = false;
        ShowCancelButton = false;
        IsTextInputMode = false;
        _confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsOpen = true;
        return _confirmTcs.Task;
    }

    public Task<string?> PromptTextAsync(
        string title,
        string message,
        string initialValue = "",
        string confirmText = "Save")
    {
        _confirmTcs?.TrySetResult(false);
        _inputTcs?.TrySetResult(null);

        Title = title;
        Message = message;
        InputText = initialValue;
        ConfirmButtonText = confirmText;
        CancelButtonText = "Cancel";
        IsDangerousAction = false;
        ShowCancelButton = true;
        IsTextInputMode = true;
        _inputTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsOpen = true;
        return _inputTcs.Task;
    }

    private void OnConfirm()
    {
        IsOpen = false;
        if (IsTextInputMode)
        {
            var tcs = _inputTcs;
            _inputTcs = null;
            tcs?.TrySetResult(InputText?.Trim());
        }
        else
        {
            var tcs = _confirmTcs;
            _confirmTcs = null;
            tcs?.TrySetResult(true);
        }
    }

    private void OnCancel()
    {
        IsOpen = false;
        var cTcs = _confirmTcs;
        var iTcs = _inputTcs;
        _confirmTcs = null;
        _inputTcs = null;
        cTcs?.TrySetResult(false);
        iTcs?.TrySetResult(null);
    }
}
