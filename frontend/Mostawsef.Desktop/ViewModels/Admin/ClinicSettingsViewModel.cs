using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mostawsef.Desktop.Services.Api;
using Mostawsef.Desktop.Services.Local;
using Mostawsef.Desktop.Services.Ui;
using Mostawsef.Desktop.Services.Updates;
using Mostawsef.Desktop.ViewModels.Shell;

namespace Mostawsef.Desktop.ViewModels.Admin;

/// <summary>Admin portal: the clinic's details (shown on printouts and used for money) and an edit form.</summary>
public partial class ClinicSettingsViewModel(
    ClinicContext clinic,
    ClinicSettingsApi api,
    IDialogService dialogs,
    IToastService toasts,
    LocalizationService localization,
    UpdateChecker updates) : ViewModelBase, ILoadablePage
{
    private bool _loaded;

    public ClinicContext Clinic => clinic;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial bool HasLoadError { get; private set; }

    /// <summary>A manual update check is running: its button is disabled.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdateCommand))]
    public partial bool IsCheckingForUpdate { get; private set; }

    public async Task ActivateAsync()
    {
        if (_loaded)
        {
            return;
        }

        // Portal already starts loading clinic settings; reuse them when present.
        if (clinic.Settings is not null)
        {
            _loaded = true;
            return;
        }

        await LoadAsync();
    }

    public void Deactivate()
    {
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(force: true);

    [RelayCommand]
    private async Task EditAsync()
    {
        if (clinic.Settings is { } settings
            && await dialogs.ShowFormAsync(
                new ClinicSettingsFormViewModel(api, clinic, settings, dialogs, localization), localization.Get("Settings.EditTitle")))
        {
            toasts.Success(localization.Get("Settings.Saved"));
        }
    }

    /// <summary>Reads the GitHub feed now (ignores the 6-hour limit). A found update shows the portal banner.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckForUpdate))]
    private async Task CheckForUpdateAsync()
    {
        IsCheckingForUpdate = true;
        try
        {
            await updates.CheckAndNotifyAsync(toasts);
        }
        finally
        {
            IsCheckingForUpdate = false;
        }
    }

    private bool CanCheckForUpdate() => !IsCheckingForUpdate;

    private async Task LoadAsync(bool force = false)
    {
        IsLoading = true;
        try
        {
            HasLoadError = !await clinic.LoadAsync(force);
            _loaded = clinic.Settings is not null;
        }
        finally
        {
            IsLoading = false;
        }
    }
}
