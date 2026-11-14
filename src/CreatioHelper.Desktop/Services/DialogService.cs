using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace CreatioHelper.Services;

public class DialogService : IDialogService
{
    private readonly IStorageProvider _storageProvider;
    private readonly Window _owner;

    public DialogService(IStorageProvider storageProvider, Window owner)
    {
        _storageProvider = storageProvider;
        _owner = owner;
    }

    public async Task<bool> ConfirmAsync(string title, string message)
    {
        var result = await ShowAsync(title, message, MsBox.Avalonia.Enums.ButtonEnum.YesNo, MsBox.Avalonia.Enums.Icon.Warning);
        return result == MsBox.Avalonia.Enums.ButtonResult.Yes;
    }

    public async Task<string?> PromptAsync(string title, string message, string? defaultValue = null)
    {
        var box = MsBox.Avalonia.MessageBoxManager.GetMessageBoxStandard(new MsBox.Avalonia.Dto.MessageBoxStandardParams
        {
            ContentTitle = title,
            ContentMessage = string.Empty,
            ButtonDefinitions = MsBox.Avalonia.Enums.ButtonEnum.OkCancel,
            Icon = MsBox.Avalonia.Enums.Icon.Question,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 520,
            MinWidth = 520,
            CanResize = true,
            InputParams = new MsBox.Avalonia.Dto.InputParams
            {
                Label = message,
                DefaultValue = defaultValue ?? string.Empty
            }
        });

        var result = await box.ShowWindowDialogAsync(_owner);
        if (result != MsBox.Avalonia.Enums.ButtonResult.Ok)
        {
            return null;
        }

        string? value = box.InputValue;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public async Task InfoAsync(string title, string message)
    {
        await ShowAsync(title, message, MsBox.Avalonia.Enums.ButtonEnum.Ok, MsBox.Avalonia.Enums.Icon.Success);
    }

    public async Task ErrorAsync(string title, string message)
    {
        await ShowAsync(title, message, MsBox.Avalonia.Enums.ButtonEnum.Ok, MsBox.Avalonia.Enums.Icon.Error);
    }

    private async Task<MsBox.Avalonia.Enums.ButtonResult> ShowAsync(
        string title,
        string message,
        MsBox.Avalonia.Enums.ButtonEnum buttons,
        MsBox.Avalonia.Enums.Icon icon)
    {
        var box = MsBox.Avalonia.MessageBoxManager.GetMessageBoxStandard(new MsBox.Avalonia.Dto.MessageBoxStandardParams
        {
            ContentTitle = title,
            ContentMessage = message,
            ButtonDefinitions = buttons,
            Icon = icon,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        });

        return await box.ShowWindowDialogAsync(_owner);
    }

    public async Task<string?> OpenFolderPickerAsync(string title)
    {
        var folders = await _storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        if (folders.Any())
        {
            return folders.First().Path.LocalPath;
        }
        return null;
    }

    public async Task<string?> OpenFilePickerAsync(string title, string[]? filters = null)
    {
        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        };

        if (filters != null && filters.Length > 0)
        {
            options.FileTypeFilter = new List<FilePickerFileType>
            {
                new("Allowed files") { Patterns = filters }
            };
        }

        var files = await _storageProvider.OpenFilePickerAsync(options);

        if (files.Any())
        {
            return files.First().Path.LocalPath;
        }
        return null;
    }

    public async Task<string?> SaveFilePickerAsync(string title, string? defaultFileName = null, string[]? filters = null)
    {
        var options = new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = defaultFileName
        };

        if (filters != null && filters.Length > 0)
        {
            options.FileTypeChoices = new List<FilePickerFileType>
            {
                new("Allowed files") { Patterns = filters }
            };
        }

        var file = await _storageProvider.SaveFilePickerAsync(options);
        return file?.Path.LocalPath;
    }
}
