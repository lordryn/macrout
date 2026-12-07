namespace Macrout.Core.Input;

public interface IInputSimulator
{
    (int X, int Y) GetCursorPosition();

    void MoveAndMouseDown(int x, int y, string button);

    void MoveAndMouseUp(int x, int y, string button);

    void MoveAndClick(int x, int y, string button);

    void KeyDown(string keyCode);

    void KeyUp(string keyCode);

    void ReleaseAllHeldInputs();
}
