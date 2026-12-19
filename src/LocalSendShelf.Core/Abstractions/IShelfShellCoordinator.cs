namespace LocalSendShelf.Core.Abstractions;

public interface IShelfShellCoordinator : IDisposable
{
    void Start();
    void ToggleShelfVisibility();
    void ShowShelfNoActivate();
    void HideShelf();
    void OpenSettingsDialog();
    void ShutdownApplication();
}
