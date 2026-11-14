using System.Threading.Tasks;

namespace CreatioHelper.Services;

public interface IDialogService
{
    Task<string?> OpenFolderPickerAsync(string title);
    Task<string?> OpenFilePickerAsync(string title, string[]? filters = null);
    Task<string?> SaveFilePickerAsync(string title, string? defaultFileName = null, string[]? filters = null);
    Task<bool> ConfirmAsync(string title, string message);
    Task<string?> PromptAsync(string title, string message, string? defaultValue = null);
    Task InfoAsync(string title, string message);
    Task ErrorAsync(string title, string message);
}
