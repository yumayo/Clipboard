namespace Clipboard;

// 積み上げ件数の丸数字の位置を、マウスカーソルとモニターの範囲から物理ピクセルで求める。
internal static class ClipboardStackCountPlacement
{
	internal const double BadgeDiameter = 24;
	private const double CursorHorizontalOffset = -32;
	private const double CursorVerticalGap = 4;

	/// <summary>
	/// カーソルから丸数字の左上までの距離を返す。
	/// OSの最小ウィンドウサイズの中央に丸数字を置いた状態を基準に、見た目の位置を調整してある。
	/// </summary>
	internal static (int X, int Y) GetCursorOffset(double scale, int minTrackWidth, int minTrackHeight)
	{
		double width = Math.Max(BadgeDiameter, minTrackWidth / scale);
		double height = Math.Max(BadgeDiameter, minTrackHeight / scale);
		double x = CursorHorizontalOffset + (width - BadgeDiameter) / 2;
		double y = (height - BadgeDiameter) / 2 - height - CursorVerticalGap;
		return ((int)Math.Round(x * scale), (int)Math.Round(y * scale));
	}

	internal static int GetBadgePixelSize(double scale)
	{
		return (int)Math.Ceiling(BadgeDiameter * scale);
	}

	/// <summary>画面の右端・上端からはみ出さない位置を返す。</summary>
	internal static (int X, int Y) Place(
		int cursorX, int cursorY, (int X, int Y) offset, int badgeSize, int monitorRight, int monitorTop)
	{
		return (Math.Min(cursorX + offset.X, monitorRight - badgeSize), Math.Max(cursorY + offset.Y, monitorTop));
	}
}
