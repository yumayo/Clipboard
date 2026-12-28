using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Clipboard;

/// <summary>
/// 積み上げ件数の丸数字をマウスカーソルの近くに表示する。
/// マウス・キーボードフックと同じスレッドで動くため、WPFのウィンドウは使わない。
/// WPFの透過ウィンドウは描画スレッドの完了を待つことがあり、描画が詰まるとフックも止まって
/// マウス全体が重くなり、フックが解除されて追従も止まる。描画は件数の変更時だけ行い、移動はOSに任せる。
/// </summary>
internal sealed class ClipboardStackCountWindow : WinForms.NativeWindow
{
	private const double FontSize = 13;
	private const double TextMaxSize = 16;
	private static readonly TimeSpan CorrectionInterval = TimeSpan.FromMilliseconds(100);
	private static readonly TimeSpan FallbackInterval = TimeSpan.FromMilliseconds(15);
	private readonly NativeMethods.LowLevelMouseProc _mouseProc;
	private readonly DispatcherTimer _positionTimer;
	private IntPtr _mouseHook;
	private (int X, int Y) _cursorOffset;
	private int _badgeSize;
	private (int X, int Y)? _lastPosition;

	public ClipboardStackCountWindow()
	{
		_mouseProc = OnMouseHook;
		// 応答の遅れでフックがOSに解除されても追従が止まらないよう、定期的にも位置を合わせる。
		_positionTimer = new DispatcherTimer(DispatcherPriority.Normal);
		_positionTimer.Tick += (_, _) => PositionNearCursor();
	}

	public void ShowCount(int count)
	{
		if (Handle == IntPtr.Zero)
		{
			CreateHandle(new WinForms.CreateParams
			{
				Caption = "クリップボードの積み上げ件数",
				Style = NativeMethods.WS_POPUP,
				ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOPMOST |
					NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE
			});
		}

		double scale = GetScale();
		_badgeSize = ClipboardStackCountPlacement.GetBadgePixelSize(scale);
		_cursorOffset = ClipboardStackCountPlacement.GetCursorOffset(
			scale,
			NativeMethods.GetSystemMetrics(NativeMethods.SM_CXMINTRACK),
			NativeMethods.GetSystemMetrics(NativeMethods.SM_CYMINTRACK));
		using (Drawing.Bitmap bitmap = RenderBadge(count.ToString(), _badgeSize, scale))
		{
			UpdateLayeredBitmap(bitmap);
		}

		PositionNearCursor();
		NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
			NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
		StartPositionTracking();
	}

	public void Close()
	{
		_positionTimer.Stop();
		if (_mouseHook != IntPtr.Zero)
		{
			if (!NativeMethods.UnhookWindowsHookEx(_mouseHook))
			{
				Logger.Warning($"ClipboardStackCountWindow: マウス移動の監視を解除できませんでした。Win32Error={Marshal.GetLastWin32Error()}");
			}
			_mouseHook = IntPtr.Zero;
		}

		if (Handle != IntPtr.Zero)
		{
			DestroyHandle();
		}
	}

	private void StartPositionTracking()
	{
		if (_positionTimer.IsEnabled)
		{
			return;
		}

		_mouseHook = NativeMethods.SetWindowsHookEx(
			NativeMethods.WH_MOUSE_LL, _mouseProc, NativeMethods.GetModuleHandle(null), 0);
		if (_mouseHook == IntPtr.Zero)
		{
			Logger.Warning($"ClipboardStackCountWindow: マウス移動の監視を開始できないため、定期的な位置更新を使用します。Win32Error={Marshal.GetLastWin32Error()}");
		}
		_positionTimer.Interval = _mouseHook == IntPtr.Zero ? FallbackInterval : CorrectionInterval;
		_positionTimer.Start();
	}

	private IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
	{
		if (nCode >= 0 && wParam == (IntPtr)NativeMethods.WM_MOUSEMOVE)
		{
			try
			{
				// 通知された移動先をそのまま使い、Dispatcherへの再通知を待たない。
				var mouse = Marshal.PtrToStructure<NativeMethods.MouseLlHookStruct>(lParam);
				PositionNearCursor(mouse.Pt);
			}
			catch (Exception ex)
			{
				Logger.Error(ex, "ClipboardStackCountWindow: マウスへの追従に失敗しました。");
			}
		}

		return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
	}

	private void PositionNearCursor()
	{
		if (NativeMethods.GetCursorPos(out var cursor))
		{
			PositionNearCursor(cursor);
		}
	}

	private void PositionNearCursor(NativeMethods.NativePoint cursor)
	{
		if (Handle == IntPtr.Zero)
		{
			return;
		}

		var position = (X: cursor.X + _cursorOffset.X, Y: cursor.Y + _cursorOffset.Y);
		var info = new NativeMethods.MonitorInfo
		{
			CbSize = (uint)Marshal.SizeOf<NativeMethods.MonitorInfo>()
		};
		if (NativeMethods.GetMonitorInfo(
			NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST), ref info))
		{
			position = ClipboardStackCountPlacement.Place(
				cursor.X, cursor.Y, _cursorOffset, _badgeSize, info.RcMonitor.Right, info.RcMonitor.Top);
		}

		if (_lastPosition == position)
		{
			return;
		}

		if (NativeMethods.SetWindowPos(Handle, IntPtr.Zero, position.X, position.Y, 0, 0,
			NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE))
		{
			_lastPosition = position;
		}
	}

	private double GetScale()
	{
		uint dpi = NativeMethods.GetDpiForWindow(Handle);
		return dpi == 0 ? 1 : dpi / 96.0;
	}

	private static Drawing.Bitmap RenderBadge(string text, int size, double scale)
	{
		var (surface, foreground) = AppTheme.BadgeColors;
		var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppPArgb);
		using var graphics = Drawing.Graphics.FromImage(bitmap);
		graphics.SmoothingMode = SmoothingMode.AntiAlias;
		graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
		graphics.Clear(Drawing.Color.Transparent);

		using var foregroundBrush = new Drawing.SolidBrush(foreground);
		using var surfaceBrush = new Drawing.SolidBrush(surface);
		float border = (float)scale;
		graphics.FillEllipse(foregroundBrush, 0, 0, size, size);
		graphics.FillEllipse(surfaceBrush, border, border, size - border * 2, size - border * 2);

		// 桁数が増えたときは丸枠に収まるよう縮小する。
		using var path = new GraphicsPath();
		using Drawing.Font font = Drawing.SystemFonts.MessageBoxFont ?? Drawing.SystemFonts.DefaultFont;
		path.AddString(text, font.FontFamily, (int)Drawing.FontStyle.Regular, (float)(FontSize * scale),
			Drawing.PointF.Empty, Drawing.StringFormat.GenericTypographic);
		Drawing.RectangleF bounds = path.GetBounds();
		if (bounds.Width > 0 && bounds.Height > 0)
		{
			float maxSize = (float)(TextMaxSize * scale);
			float textScale = Math.Min(1, Math.Min(maxSize / bounds.Width, maxSize / bounds.Height));
			graphics.TranslateTransform(size / 2f, size / 2f);
			graphics.ScaleTransform(textScale, textScale);
			graphics.TranslateTransform(-(bounds.X + bounds.Width / 2), -(bounds.Y + bounds.Height / 2));
			graphics.FillPath(foregroundBrush, path);
		}

		return bitmap;
	}

	private void UpdateLayeredBitmap(Drawing.Bitmap bitmap)
	{
		IntPtr deviceContext = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
		IntPtr bitmapHandle = IntPtr.Zero;
		IntPtr previousBitmap = IntPtr.Zero;
		try
		{
			bitmapHandle = bitmap.GetHbitmap(Drawing.Color.FromArgb(0));
			previousBitmap = NativeMethods.SelectObject(deviceContext, bitmapHandle);
			var size = new NativeMethods.NativePoint { X = bitmap.Width, Y = bitmap.Height };
			var source = new NativeMethods.NativePoint();
			var blend = new NativeMethods.BlendFunction
			{
				SourceConstantAlpha = 255,
				AlphaFormat = NativeMethods.AC_SRC_ALPHA
			};
			if (!NativeMethods.UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size,
				deviceContext, ref source, 0, ref blend, NativeMethods.ULW_ALPHA))
			{
				Logger.Warning($"ClipboardStackCountWindow: 積み上げ件数を描画できませんでした。Win32Error={Marshal.GetLastWin32Error()}");
			}
		}
		finally
		{
			if (previousBitmap != IntPtr.Zero)
			{
				NativeMethods.SelectObject(deviceContext, previousBitmap);
			}
			if (bitmapHandle != IntPtr.Zero)
			{
				NativeMethods.DeleteObject(bitmapHandle);
			}
			if (deviceContext != IntPtr.Zero)
			{
				NativeMethods.DeleteDC(deviceContext);
			}
		}
	}
}
