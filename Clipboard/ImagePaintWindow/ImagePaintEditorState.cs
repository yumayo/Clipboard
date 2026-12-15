using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace Clipboard;

internal sealed class ImagePaintEditorState
{
	internal PaintElementHistory History { get; } = new();

	internal PaintToolState Tools { get; } = new();

	internal PaintDragState Drag { get; } = new();

	internal MiddleButtonPanState MiddleButtonPan { get; } = new();

	internal ImagePaintWorkspaceState Workspace { get; } = new();

	internal Dictionary<PaintRectangle, ImagePaintOutlineNumberLabel> OutlineNumberLabels { get; } = new();

	internal bool HasPaintChanges { get; set; }
}

internal sealed class ImagePaintWorkspaceState
{
	internal double CanvasWidth { get; set; }

	internal double CanvasHeight { get; set; }
}

internal sealed class PaintElementHistory
{
	// 現在表示している要素を重なり順に保持する。
	internal List<UIElement> CompletedElements { get; } = new();

	internal List<PaintHistoryAction> UndoActions { get; } = new();

	internal List<PaintHistoryAction> RedoActions { get; } = new();

	// 元に戻す・やり直しで再表示できる、現在は非表示の要素。
	internal IEnumerable<UIElement> DetachedElements
	{
		get
		{
			var completedElements = new HashSet<UIElement>(CompletedElements);
			var detachedElements = new HashSet<UIElement>();
			foreach (PaintHistoryAction action in UndoActions.Concat(RedoActions))
			{
				if (!completedElements.Contains(action.Element) && detachedElements.Add(action.Element))
				{
					yield return action.Element;
				}
			}
		}
	}
}

internal enum PaintHistoryActionKind
{
	Add,
	Delete
}

// Indexは削除時のCompletedElements内の位置で、元に戻すときに同じ重なり順へ戻すために使う。
internal sealed record PaintHistoryAction(PaintHistoryActionKind Kind, UIElement Element, int Index);

internal sealed class PaintToolState
{
	internal double PaintStrokeThickness { get; set; }

	internal double CurrentArrowTextFontSize { get; set; }

	internal bool IsUpdatingStrokeThicknessTextBox { get; set; }

	internal bool IsUpdatingFontSizeTextBox { get; set; }

	internal bool ShowOutlineNumbers { get; set; }

	internal PaintRectangle? ActivePaintRectangle { get; set; }

	internal ArrowTextRectangle? ActiveArrowTextRectangle { get; set; }

	internal PaintMode PaintMode { get; set; } = PaintMode.RedOutlineRectangle;
}

internal sealed class PaintDragState
{
	internal Point StartPoint { get; set; }

	internal UIElement? Element { get; set; }
}

internal sealed class MiddleButtonPanState
{
	internal Point StartPoint { get; set; }

	internal double StartHorizontalOffset { get; set; }

	internal double StartVerticalOffset { get; set; }

	internal Cursor? PreviousOverrideCursor { get; set; }

	internal bool IsPanning { get; set; }
}
