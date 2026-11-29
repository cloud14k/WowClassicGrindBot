using Game;

using SixLabors.ImageSharp;

using System;
using System.Threading;

namespace CoreTests;

internal sealed class MockWoWProcess : IMouseInput
{
    public bool RightClick(Point p)
    {
        throw new NotImplementedException();
    }

    public void LeftClick(Point p)
    {
        throw new NotImplementedException();
    }

    public bool SetCursorPos(Point p)
    {
        throw new NotImplementedException();
    }

    public void InteractMouseOver(CancellationToken token)
    {
        throw new NotImplementedException();
    }
}
