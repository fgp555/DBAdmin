using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DBAdmin;

public partial class MainWindow
{
    private const int MouseMoveMessage = 0x0200;
    private const int MiddleButtonDown = 0x0207;
    private const int MiddleButtonUp = 0x0208;
    private const int NonClientMiddleButtonDown = 0x00A7;
    private const int CaptureChanged = 0x0215;
    private const int CancelMode = 0x001F;
    private const int SetCursorMessage = 0x0020;
    private const uint MoveOnly = 0x0015; // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE

    private (ScreenPoint Cursor, ScreenRect Window)? middleDragStart;
    private bool middleDragMoving;
    private Cursor? previousDragCursor;
    private bool middleDragCursorActive;

    private nint MiddleDragWindowProc(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case MiddleButtonDown:
            case NonClientMiddleButtonDown:
                if (WindowState == WindowState.Minimized || !GetCursorPos(out var cursor) || !GetWindowRect(handle, out var bounds))
                    break;
                SetCapture(handle);
                if (GetCapture() == handle)
                {
                    middleDragStart = (cursor, bounds);
                    middleDragMoving = false;
                    ShowMiddleDragCursor();
                    handled = true;
                }
                break;
            case MouseMoveMessage when middleDragStart is not null:
                MoveWithMiddleButton(handle);
                handled = true;
                break;
            case SetCursorMessage when middleDragStart is not null:
                Mouse.SetCursor(Cursors.Hand);
                handled = true;
                return 1;
            case MiddleButtonUp when middleDragStart is not null:
                EndMiddleDrag(handle);
                handled = true;
                break;
            case CancelMode when middleDragStart is not null:
                EndMiddleDrag(handle);
                break;
            case CaptureChanged:
                middleDragStart = null;
                RestoreMiddleDragCursor();
                break;
        }

        return 0;
    }

    private void MoveWithMiddleButton(nint handle)
    {
        if (middleDragStart is not { } start || !GetCursorPos(out var cursor))
            return;

        if (!middleDragMoving)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (Math.Abs(cursor.X - start.Cursor.X) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX &&
                Math.Abs(cursor.Y - start.Cursor.Y) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY)
                return;

            if (WindowState == WindowState.Maximized)
            {
                var fraction = Math.Clamp((start.Cursor.X - start.Window.Left) / (double)start.Window.Width, 0, 1);
                WindowState = WindowState.Normal;
                if (!GetWindowRect(handle, out var restored))
                    return;

                var left = cursor.X - (int)Math.Round(fraction * restored.Width);
                var top = cursor.Y - (int)Math.Round(17 * dpi.DpiScaleY);
                SetWindowPos(handle, 0, left, top, 0, 0, MoveOnly);
                if (GetWindowRect(handle, out restored))
                    middleDragStart = (cursor, restored);
                if (GetCapture() != handle)
                    SetCapture(handle);
                if (GetCapture() == handle)
                    ShowMiddleDragCursor();
                else
                    EndMiddleDrag(handle);
                middleDragMoving = true;
                return;
            }

            middleDragMoving = true;
        }

        SetWindowPos(handle, 0, start.Window.Left + cursor.X - start.Cursor.X,
            start.Window.Top + cursor.Y - start.Cursor.Y, 0, 0, MoveOnly);
    }

    private void EndMiddleDrag(nint handle)
    {
        middleDragStart = null;
        if (GetCapture() == handle)
            ReleaseCapture();
        RestoreMiddleDragCursor();
    }

    private void ShowMiddleDragCursor()
    {
        if (!middleDragCursorActive)
        {
            previousDragCursor = Mouse.OverrideCursor;
            middleDragCursorActive = true;
        }
        Mouse.OverrideCursor = Cursors.Hand;
        Mouse.SetCursor(Cursors.Hand);
    }

    private void RestoreMiddleDragCursor()
    {
        if (!middleDragCursorActive)
            return;
        middleDragCursorActive = false;
        Mouse.OverrideCursor = previousDragCursor;
        previousDragCursor = null;
        Mouse.UpdateCursor();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out ScreenRect bounds);
    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetCapture();
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
