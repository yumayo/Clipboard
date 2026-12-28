namespace Clipboard;

// 画像を大量に展開したままにするとWPFの描画がメモリ不足で失敗するため、
// ギャラリーで展開する解像度と、保持する範囲を制限する。
internal static class ClipboardGalleryThumbnailPolicy
{
	private static readonly int[] DecodePixelSizes = { 300, 600, 1200 };

	/// <summary>表示サイズを満たす最小の展開解像度を返す。</summary>
	internal static int SelectDecodePixelSize(double displaySize, double dpiScale)
	{
		double requiredPixels = displaySize * (double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1);
		foreach (int pixelSize in DecodePixelSizes)
		{
			if (requiredPixels <= pixelSize)
			{
				return pixelSize;
			}
		}

		return DecodePixelSizes[^1];
	}

	/// <summary>表示範囲の上端を0とした位置から、表示範囲までの距離を返す。見えている場合は0。</summary>
	internal static double DistanceFromViewport(double top, double height, double viewportHeight)
	{
		return Math.Max(0, Math.Max(-(top + height), top - viewportHeight));
	}

	/// <summary>スクロール直後に空白が見えにくいよう、前後1画面分までは画像を保持する。</summary>
	internal static bool ShouldKeepThumbnail(double distance, double viewportHeight)
	{
		return viewportHeight > 0 && distance <= viewportHeight;
	}
}
