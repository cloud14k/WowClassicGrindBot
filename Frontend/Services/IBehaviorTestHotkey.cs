namespace Frontend.Services;

public interface IBehaviorTestHotkey
{
    event Action? Pressed;
    void Activate();
    void Deactivate();
}
