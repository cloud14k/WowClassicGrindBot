using SixLabors.ImageSharp;

using System.Threading;

namespace Game;

public interface IMouseInput
{
    bool SetCursorPos(Point p);

    bool RightClick(Point p);

    void LeftClick(Point p);

    void InteractMouseOver(CancellationToken token);
}
