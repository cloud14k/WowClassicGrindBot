using SixLabors.ImageSharp;

using SharedLib;

using System.Threading;

namespace Game;

public interface IInput
{
    void KeyDown(int key);

    void KeyUp(int key);

    int PressRandom(int key, int milliseconds);

    int PressRandom(int key, int milliseconds, CancellationToken token);

    int PressRandomWithModifier(int key, ModifierKey modifier, int milliseconds, CancellationToken token);

    void PressFixed(int key, int milliseconds, CancellationToken token);

    bool SetCursorPos(Point p);

    bool RightClick(Point p);

    void LeftClick(Point p);

    void SendText(string text);
}
