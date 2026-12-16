using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Polygon = System.Windows.Shapes.Polygon;
using Polyline = System.Windows.Shapes.Polyline;
using Rectangle = System.Windows.Shapes.Rectangle;
using static Clipboard.ImagePaintMetrics;

namespace Clipboard;

internal sealed class ArrowTextRectangle : Canvas
{
	private const int VirtualKeyImeOn = 0x16;
	private const int VirtualKeyImeOff = 0x1A;

	private double _canvasWidth;
	private double _canvasHeight;
	private readonly Rectangle _rectangle;
	private readonly Polyline _arrowLine;
	private readonly Polygon _arrowHead;
	private readonly Rectangle _arrowTipHandle;
	private readonly TextBox _textBox;
	private readonly Dictionary<ResizeHandleKind, Rectangle> _resizeHandles = new();
	private readonly Stack<string> _redoTextSnapshots = new();
	private double _strokeThickness;
	private double _arrowHeadLength;
	private double _arrowHeadWidth;
	private Rect _textRectangleBounds = Rect.Empty;
	private Point _arrowTip;
	private Point _arrowDragStartPoint;
	private Point _arrowDragStartTip;
	private double _arrowDragGrabAlongDirection;
	private double _arrowDragGrabAlongNormal;
	private Point _rectangleDragStartPoint;
	private Rect _rectangleDragStartBounds = Rect.Empty;
	private Point _resizeDragStartPoint;
	private Rect _resizeDragStartBounds = Rect.Empty;
	private ResizeHandleKind _activeResizeHandle;
	private bool _isArrowTipCustomized;
	private bool _isDraggingArrowTip;
	private bool _isDraggingRectangle;
	private bool _isResizingRectangle;
	private bool _isApplyingTextHistory;
	private bool _isEditingChromeVisible = true;
	private bool _isHandlingImeOnOffKeys;

	public ArrowTextRectangle(double canvasWidth, double canvasHeight, double strokeThickness, double textFontSize)
	{
		_canvasWidth = canvasWidth;
		_canvasHeight = canvasHeight;
		_strokeThickness = strokeThickness;
		_arrowHeadLength = CalculateArrowHeadLength(strokeThickness);
		_arrowHeadWidth = CalculateArrowHeadWidth(strokeThickness);
		Width = canvasWidth;
		Height = canvasHeight;
		ClipToBounds = false;

		_arrowLine = new Polyline
		{
			Stroke = ArrowBrush,
			StrokeThickness = strokeThickness,
			StrokeLineJoin = PenLineJoin.Round,
			StrokeStartLineCap = PenLineCap.Round,
			StrokeEndLineCap = PenLineCap.Flat,
			IsHitTestVisible = false
		};
		_arrowHead = new Polygon
		{
			Fill = ArrowBrush,
			Cursor = Cursors.SizeAll,
			IsHitTestVisible = true
		};
		_arrowHead.MouseLeftButtonDown += ArrowHead_MouseLeftButtonDown;
		_arrowHead.MouseMove += ArrowHead_MouseMove;
		_arrowHead.MouseLeftButtonUp += ArrowHead_MouseLeftButtonUp;
		_arrowTipHandle = CreateEditingHandle(Cursors.SizeAll);
		_arrowTipHandle.MouseLeftButtonDown += ArrowHead_MouseLeftButtonDown;
		_arrowTipHandle.MouseMove += ArrowHead_MouseMove;
		_arrowTipHandle.MouseLeftButtonUp += ArrowHead_MouseLeftButtonUp;
		_rectangle = new Rectangle
		{
			Fill = Brushes.White,
			Stroke = ArrowBrush,
			StrokeThickness = strokeThickness,
			SnapsToDevicePixels = true,
			Cursor = Cursors.SizeAll
		};
		_rectangle.MouseLeftButtonDown += Rectangle_MouseLeftButtonDown;
		_rectangle.MouseMove += Rectangle_MouseMove;
		_rectangle.MouseLeftButtonUp += Rectangle_MouseLeftButtonUp;
		_textBox = new TextBox
		{
			AcceptsReturn = true,
			Background = Brushes.Transparent,
			BorderThickness = new Thickness(0),
			CaretBrush = Brushes.Black,
			FontFamily = new FontFamily(ArrowTextFontFamilyName),
			FontSize = textFontSize,
			Foreground = Brushes.Black,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			MinHeight = 0,
			MinWidth = 0,
			Padding = new Thickness(0),
			TextWrapping = TextWrapping.Wrap,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
		};
		_textBox.GotKeyboardFocus += TextBox_GotKeyboardFocus;
		_textBox.LostKeyboardFocus += TextBox_LostKeyboardFocus;
		_textBox.TextChanged += TextBox_TextChanged;

		foreach (ResizeHandleKind resizeHandleKind in Enum.GetValues<ResizeHandleKind>())
		{
			_resizeHandles.Add(resizeHandleKind, CreateResizeHandle(resizeHandleKind));
		}

		Children.Add(_rectangle);
		Children.Add(_textBox);
		Children.Add(_arrowLine);
		Children.Add(_arrowHead);
		foreach (Rectangle resizeHandle in _resizeHandles.Values)
		{
			Children.Add(resizeHandle);
		}
		Children.Add(_arrowTipHandle);

		IsHitTestVisibleChanged += (_, _) => UpdateEditingAvailability();
		IsEnabledChanged += (_, _) => UpdateEditingAvailability();
	}

	public event EventHandler? TextInputFocused;

	// 枠・リサイズハンドル・矢印をつかんだときに通知する。
	public event EventHandler? Selected;

	public event EventHandler? Changed;

	public Rect TextRectangleBounds => _textRectangleBounds;

	public Rect RenderBounds
	{
		get
		{
			if (_textRectangleBounds.IsEmpty)
			{
				return Rect.Empty;
			}

			Rect bounds = _textRectangleBounds;
			bounds.Union(_arrowTip);
			double arrowInset = Math.Max(_arrowHeadLength, _strokeThickness);
			bounds.Inflate(arrowInset, arrowInset);
			return bounds;
		}
	}

	public double TextFontSize => _textBox.FontSize;

	public double StrokeThickness => _strokeThickness;

	public string Text => _textBox.Text;

	public Point ArrowTip => _arrowTip;

	public bool IsTextInputEmpty => _textBox.Text.Length == 0;

	public bool IsTextInputFocused => _textBox.IsKeyboardFocusWithin;

	public bool CanUndoTextInput => _textBox.CanUndo || _textBox.Text.Length > 0;

	public bool CanRedoTextInput => _textBox.CanRedo || _redoTextSnapshots.Count > 0;

	public bool IsDrawable =>
		_textRectangleBounds.Width >= MinArrowTextRectangleWidth &&
		_textRectangleBounds.Height >= MinArrowTextRectangleHeight;

	public void SetEditingChromeVisible(bool visible)
	{
		_isEditingChromeVisible = visible;
		UpdateEditingChromeVisibility();
	}

	private void UpdateEditingAvailability()
	{
		bool canEdit = IsHitTestVisible && IsEnabled;
		_textBox.IsReadOnly = !canEdit;
		_textBox.Focusable = canEdit;
		_textBox.IsTabStop = canEdit;
		if (!canEdit)
		{
			_isDraggingRectangle = false;
			_isResizingRectangle = false;
			_isDraggingArrowTip = false;
			if (IsMouseCaptureWithin) Mouse.Capture(null);
		}

		UpdateEditingChromeVisibility();
	}

	private void UpdateEditingChromeVisibility()
	{
		Visibility visibility = _isEditingChromeVisible && IsHitTestVisible && IsEnabled
			? Visibility.Visible
			: Visibility.Collapsed;
		_arrowTipHandle.Visibility = visibility;
		foreach (Rectangle resizeHandle in _resizeHandles.Values)
		{
			resizeHandle.Visibility = visibility;
		}
	}

	public void Update(Point startPoint, Point currentPoint)
	{
		double left = Math.Min(startPoint.X, currentPoint.X);
		double top = Math.Min(startPoint.Y, currentPoint.Y);
		double width = Math.Abs(currentPoint.X - startPoint.X);
		double height = Math.Abs(currentPoint.Y - startPoint.Y);
		SetTextRectangleBounds(new Rect(left, top, width, height), notifyChanged: false);

		if (!_isArrowTipCustomized)
		{
			_arrowTip = CalculateDefaultArrowTip(_textRectangleBounds);
		}

		UpdateArrow(_textRectangleBounds);
		Changed?.Invoke(this, EventArgs.Empty);
	}

	public void RestoreState(Rect textRectangleBounds, Point arrowTip, string text)
	{
		SetTextRectangleBounds(textRectangleBounds, notifyChanged: false);
		_arrowTip = arrowTip;
		_isArrowTipCustomized = true;
		bool wasUndoEnabled = _textBox.IsUndoEnabled;
		_textBox.IsUndoEnabled = false;
		try
		{
			_textBox.Text = text;
		}
		finally
		{
			_textBox.IsUndoEnabled = wasUndoEnabled;
		}

		_redoTextSnapshots.Clear();
		UpdateArrow(_textRectangleBounds);
	}

	private void SetTextRectangleBounds(Rect bounds, bool notifyChanged = true)
	{
		_textRectangleBounds = bounds;
		Canvas.SetLeft(_rectangle, bounds.Left);
		Canvas.SetTop(_rectangle, bounds.Top);
		_rectangle.Width = bounds.Width;
		_rectangle.Height = bounds.Height;

		double textInset = _strokeThickness + ArrowTextPadding;
		Canvas.SetLeft(_textBox, bounds.Left + textInset);
		Canvas.SetTop(_textBox, bounds.Top + textInset);
		_textBox.Width = Math.Max(0, bounds.Width - textInset * 2);
		_textBox.Height = Math.Max(0, bounds.Height - textInset * 2);
		PositionResizeHandles(bounds);
		if (notifyChanged)
		{
			Changed?.Invoke(this, EventArgs.Empty);
		}
	}

	public void FocusTextInput()
	{
		if (!IsHitTestVisible || !IsEnabled) return;
		_textBox.Focus();
		_textBox.CaretIndex = _textBox.Text.Length;
	}

	public void UndoTextInput()
	{
		if (!CanUndoTextInput)
		{
			return;
		}

		string previousText = _textBox.Text;
		ApplyTextHistoryChange(() =>
		{
			if (_textBox.CanUndo)
			{
				_textBox.Undo();
				return;
			}

			_textBox.Text = string.Empty;
		});
		if (_textBox.Text != previousText)
		{
			_redoTextSnapshots.Push(previousText);
		}

		_textBox.CaretIndex = _textBox.Text.Length;
	}

	public void RedoTextInput()
	{
		if (!CanRedoTextInput)
		{
			return;
		}

		ApplyTextHistoryChange(() =>
		{
			if (_textBox.CanRedo)
			{
				_textBox.Redo();
				if (_redoTextSnapshots.Count > 0)
				{
					_redoTextSnapshots.Pop();
				}

				return;
			}

			_textBox.Text = _redoTextSnapshots.Pop();
		});
		_textBox.CaretIndex = _textBox.Text.Length;
	}

	private void TextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		TextInputFocused?.Invoke(this, EventArgs.Empty);
		StartImeOnOffKeyHandling();
		// 描画面からマウス操作中にフォーカスを移すと、IMEが入力欄へ再び関連付けられず
		// 半角/全角などで切り替えられなくなるため、フォーカスが確定した後に関連付け直す。
		_textBox.Dispatcher.BeginInvoke(new Action(RefreshInputMethod), DispatcherPriority.Input);
	}

	private void RefreshInputMethod()
	{
		if (!_textBox.IsKeyboardFocused || _textBox.IsReadOnly)
		{
			return;
		}

		try
		{
			InputMethod.SetIsInputMethodEnabled(_textBox, false);
			InputMethod.SetIsInputMethodEnabled(_textBox, true);
		}
		catch (Exception ex) when (ex is InvalidOperationException || ex is System.Runtime.InteropServices.COMException)
		{
			Logger.Debug($"ArrowTextRectangle: 文字入力欄のIMEの再関連付けに失敗しました。{ex.Message}");
		}
	}

	private void TextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		StopImeOnOffKeyHandling();
	}

	// IMEがVK_IME_ON/VK_IME_OFFを処理せずに入力欄へ渡したときだけ、ここでIMEのON/OFFを切り替える。
	// WPFのKeyにはこれらのキーがなくTSFへ渡せないため、Google日本語入力などでは
	// F13/F14をVK_IME_ON/VK_IME_OFFに変換するツールで切り替えられないことがある。
	private void StartImeOnOffKeyHandling()
	{
		if (_isHandlingImeOnOffKeys)
		{
			return;
		}

		ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;
		_isHandlingImeOnOffKeys = true;
	}

	private void StopImeOnOffKeyHandling()
	{
		if (!_isHandlingImeOnOffKeys)
		{
			return;
		}

		ComponentDispatcher.ThreadPreprocessMessage -= ComponentDispatcher_ThreadPreprocessMessage;
		_isHandlingImeOnOffKeys = false;
	}

	private void ComponentDispatcher_ThreadPreprocessMessage(ref MSG msg, ref bool handled)
	{
		if (handled || (msg.message != NativeMethods.WM_KEYDOWN && msg.message != NativeMethods.WM_SYSKEYDOWN))
		{
			return;
		}

		int virtualKey = unchecked((int)msg.wParam.ToInt64());
		if (virtualKey != VirtualKeyImeOn && virtualKey != VirtualKeyImeOff)
		{
			return;
		}

		// フォーカスを失ったまま購読が残っても、他の入力欄やウィンドウのキーは扱わない。
		if (!_textBox.IsKeyboardFocused)
		{
			StopImeOnOffKeyHandling();
			return;
		}

		if (_textBox.IsReadOnly ||
			!InputMethod.GetIsInputMethodEnabled(_textBox) ||
			PresentationSource.FromVisual(_textBox) is not HwndSource source ||
			source.Handle != msg.hwnd)
		{
			return;
		}

		try
		{
			InputMethod.Current.ImeState = virtualKey == VirtualKeyImeOn
				? InputMethodState.On
				: InputMethodState.Off;
			handled = true;
		}
		catch (Exception ex) when (ex is InvalidOperationException || ex is System.Runtime.InteropServices.COMException)
		{
			Logger.Debug($"ArrowTextRectangle: 文字入力欄のIMEのON/OFF切り替えに失敗しました。{ex.Message}");
		}
	}

	private void TextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (!_isApplyingTextHistory)
		{
			_redoTextSnapshots.Clear();
		}

		Changed?.Invoke(this, EventArgs.Empty);
	}

	private void ApplyTextHistoryChange(Action action)
	{
		_isApplyingTextHistory = true;
		try
		{
			action();
		}
		finally
		{
			_isApplyingTextHistory = false;
		}
	}

	public void SetTextFontSize(double fontSize)
	{
		_textBox.FontSize = fontSize;
	}

	public void SetCanvasSize(double canvasWidth, double canvasHeight)
	{
		_canvasWidth = canvasWidth;
		_canvasHeight = canvasHeight;
		Width = canvasWidth;
		Height = canvasHeight;
	}

	public void ShiftContent(double offsetX, double offsetY)
	{
		var offset = new Vector(offsetX, offsetY);
		SetTextRectangleBounds(ShiftRect(_textRectangleBounds, offsetX, offsetY), notifyChanged: false);
		_arrowDragStartPoint += offset;
		_arrowTip += offset;
		_arrowDragStartTip += offset;
		_rectangleDragStartPoint += offset;
		_rectangleDragStartBounds = ShiftRect(_rectangleDragStartBounds, offsetX, offsetY);
		_resizeDragStartPoint += offset;
		_resizeDragStartBounds = ShiftRect(_resizeDragStartBounds, offsetX, offsetY);
		UpdateArrow(_textRectangleBounds);
	}

	public void SetStrokeThickness(double strokeThickness)
	{
		if (Math.Abs(_strokeThickness - strokeThickness) < 0.001)
		{
			return;
		}

		_strokeThickness = strokeThickness;
		_arrowHeadLength = CalculateArrowHeadLength(strokeThickness);
		_arrowHeadWidth = CalculateArrowHeadWidth(strokeThickness);
		_arrowLine.StrokeThickness = strokeThickness;
		_rectangle.StrokeThickness = strokeThickness;
		if (!_textRectangleBounds.IsEmpty)
		{
			SetTextRectangleBounds(_textRectangleBounds, notifyChanged: false);
			UpdateArrow(_textRectangleBounds);
			Changed?.Invoke(this, EventArgs.Empty);
		}
	}

	public Action PrepareForRender()
	{
		// 自動保存でもフォーカス・選択範囲を維持し、キャレットや選択色だけを描画から除く。
		Brush caretBrush = _textBox.CaretBrush;
		double selectionOpacity = _textBox.SelectionOpacity;
		Brush selectionTextBrush = _textBox.SelectionTextBrush;
		_textBox.SetCurrentValue(TextBox.CaretBrushProperty, Brushes.Transparent);
		_textBox.SetCurrentValue(TextBox.SelectionOpacityProperty, 0.0);
		_textBox.SetCurrentValue(TextBox.SelectionTextBrushProperty, _textBox.Foreground);
		return () =>
		{
			_textBox.SetCurrentValue(TextBox.CaretBrushProperty, caretBrush);
			_textBox.SetCurrentValue(TextBox.SelectionOpacityProperty, selectionOpacity);
			_textBox.SetCurrentValue(TextBox.SelectionTextBrushProperty, selectionTextBrush);
		};
	}

	private void Rectangle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		Selected?.Invoke(this, EventArgs.Empty);
		_isDraggingRectangle = true;
		_isArrowTipCustomized = true;
		_rectangleDragStartPoint = e.GetPosition(this);
		_rectangleDragStartBounds = _textRectangleBounds;
		_rectangle.CaptureMouse();
		e.Handled = true;
	}

	private void Rectangle_MouseMove(object sender, MouseEventArgs e)
	{
		if (!_isDraggingRectangle)
		{
			return;
		}

		MoveTextRectangle(e.GetPosition(this) - _rectangleDragStartPoint);
		e.Handled = true;
	}

	private void Rectangle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (!_isDraggingRectangle)
		{
			return;
		}

		MoveTextRectangle(e.GetPosition(this) - _rectangleDragStartPoint);
		_isDraggingRectangle = false;
		_rectangle.ReleaseMouseCapture();
		e.Handled = true;
	}

	private void MoveTextRectangle(Vector offset)
	{
		Rect movedBounds = _rectangleDragStartBounds;
		movedBounds.Offset(offset.X, offset.Y);
		SetTextRectangleBounds(movedBounds, notifyChanged: false);
		UpdateArrow(_textRectangleBounds);
		Changed?.Invoke(this, EventArgs.Empty);
	}

	private static Rectangle CreateEditingHandle(Cursor cursor)
	{
		return new Rectangle
		{
			Width = ArrowResizeHandleSize,
			Height = ArrowResizeHandleSize,
			RadiusX = ArrowResizeHandleSize / 2,
			RadiusY = ArrowResizeHandleSize / 2,
			Fill = Brushes.White,
			Stroke = Brushes.Gray,
			StrokeThickness = 1.5,
			Cursor = cursor
		};
	}

	private Rectangle CreateResizeHandle(ResizeHandleKind resizeHandleKind)
	{
		Rectangle resizeHandle = CreateEditingHandle(GetResizeHandleCursor(resizeHandleKind));
		resizeHandle.Tag = resizeHandleKind;
		resizeHandle.MouseLeftButtonDown += ResizeHandle_MouseLeftButtonDown;
		resizeHandle.MouseMove += ResizeHandle_MouseMove;
		resizeHandle.MouseLeftButtonUp += ResizeHandle_MouseLeftButtonUp;
		return resizeHandle;
	}

	private static Cursor GetResizeHandleCursor(ResizeHandleKind resizeHandleKind)
	{
		return resizeHandleKind is ResizeHandleKind.TopLeft or ResizeHandleKind.BottomRight
			? Cursors.SizeNWSE
			: Cursors.SizeNESW;
	}

	private void PositionResizeHandles(Rect bounds)
	{
		PositionResizeHandle(ResizeHandleKind.TopLeft, bounds.Left, bounds.Top);
		PositionResizeHandle(ResizeHandleKind.TopRight, bounds.Right, bounds.Top);
		PositionResizeHandle(ResizeHandleKind.BottomLeft, bounds.Left, bounds.Bottom);
		PositionResizeHandle(ResizeHandleKind.BottomRight, bounds.Right, bounds.Bottom);
	}

	private void PositionResizeHandle(ResizeHandleKind resizeHandleKind, double x, double y)
	{
		if (!_resizeHandles.TryGetValue(resizeHandleKind, out Rectangle? resizeHandle))
		{
			return;
		}

		Canvas.SetLeft(resizeHandle, x - ArrowResizeHandleSize / 2);
		Canvas.SetTop(resizeHandle, y - ArrowResizeHandleSize / 2);
	}

	private void ResizeHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (sender is not Rectangle resizeHandle || resizeHandle.Tag is not ResizeHandleKind resizeHandleKind)
		{
			return;
		}

		Selected?.Invoke(this, EventArgs.Empty);
		_isResizingRectangle = true;
		_isArrowTipCustomized = true;
		_activeResizeHandle = resizeHandleKind;
		_resizeDragStartPoint = e.GetPosition(this);
		_resizeDragStartBounds = _textRectangleBounds;
		resizeHandle.CaptureMouse();
		e.Handled = true;
	}

	private void ResizeHandle_MouseMove(object sender, MouseEventArgs e)
	{
		if (!_isResizingRectangle)
		{
			return;
		}

		ResizeTextRectangle(e.GetPosition(this) - _resizeDragStartPoint);
		e.Handled = true;
	}

	private void ResizeHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (!_isResizingRectangle)
		{
			return;
		}

		ResizeTextRectangle(e.GetPosition(this) - _resizeDragStartPoint);
		_isResizingRectangle = false;
		if (sender is Rectangle resizeHandle)
		{
			resizeHandle.ReleaseMouseCapture();
		}

		e.Handled = true;
	}

	private void ResizeTextRectangle(Vector offset)
	{
		if (_resizeDragStartBounds.IsEmpty)
		{
			return;
		}

		double left = _resizeDragStartBounds.Left;
		double top = _resizeDragStartBounds.Top;
		double right = _resizeDragStartBounds.Right;
		double bottom = _resizeDragStartBounds.Bottom;
		double minWidth = MinArrowTextRectangleWidth;
		double minHeight = MinArrowTextRectangleHeight;

		if (_activeResizeHandle is ResizeHandleKind.TopLeft or ResizeHandleKind.BottomLeft)
		{
			left = Math.Min(left + offset.X, right - minWidth);
		}
		else
		{
			right = Math.Max(right + offset.X, left + minWidth);
		}

		if (_activeResizeHandle is ResizeHandleKind.TopLeft or ResizeHandleKind.TopRight)
		{
			top = Math.Min(top + offset.Y, bottom - minHeight);
		}
		else
		{
			bottom = Math.Max(bottom + offset.Y, top + minHeight);
		}

		SetTextRectangleBounds(new Rect(left, top, right - left, bottom - top), notifyChanged: false);
		UpdateArrow(_textRectangleBounds);
		Changed?.Invoke(this, EventArgs.Empty);
	}

	private void ArrowHead_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		Selected?.Invoke(this, EventArgs.Empty);
		_isDraggingArrowTip = true;
		_isArrowTipCustomized = true;
		_arrowDragStartPoint = e.GetPosition(this);
		_arrowDragStartTip = _arrowTip;
		Vector arrowDirection = GetArrowDirection(_textRectangleBounds, _arrowTip, out _, out _);
		arrowDirection.Normalize();
		Vector arrowNormal = new(-arrowDirection.Y, arrowDirection.X);
		Vector grabOffset = _arrowDragStartPoint - _arrowTip;
		_arrowDragGrabAlongDirection = Vector.Multiply(grabOffset, arrowDirection);
		_arrowDragGrabAlongNormal = Vector.Multiply(grabOffset, arrowNormal);
		if (sender is UIElement handle) handle.CaptureMouse();
		e.Handled = true;
	}

	private void ArrowHead_MouseMove(object sender, MouseEventArgs e)
	{
		if (!_isDraggingArrowTip)
		{
			return;
		}

		MoveArrowTipFromDragPoint(e.GetPosition(this));
		e.Handled = true;
	}

	private void ArrowHead_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (!_isDraggingArrowTip)
		{
			return;
		}

		MoveArrowTipFromDragPoint(e.GetPosition(this));
		_isDraggingArrowTip = false;
		if (sender is UIElement handle) handle.ReleaseMouseCapture();
		e.Handled = true;
	}

	private void MoveArrowTipFromDragPoint(Point dragPoint)
	{
		Point tipPoint = _arrowDragStartTip + (dragPoint - _arrowDragStartPoint);
		for (int i = 0; i < 3; i++)
		{
			Vector arrowDirection = GetArrowDirection(_textRectangleBounds, tipPoint, out _, out _);
			arrowDirection.Normalize();
			Vector arrowNormal = new(-arrowDirection.Y, arrowDirection.X);
			tipPoint = dragPoint -
				arrowDirection * _arrowDragGrabAlongDirection -
				arrowNormal * _arrowDragGrabAlongNormal;
		}

		MoveArrowTip(tipPoint);
	}

	private void MoveArrowTip(Point point)
	{
		_arrowTip = point;
		UpdateArrow(_textRectangleBounds);
		Changed?.Invoke(this, EventArgs.Empty);
	}

	private Point CalculateDefaultArrowTip(Rect rectangleBounds)
	{
		double leftSpace = rectangleBounds.Left;
		double rightSpace = Math.Max(0, _canvasWidth - rectangleBounds.Right);
		bool useLeft = leftSpace >= rightSpace;
		double attachX = useLeft ? rectangleBounds.Left : rectangleBounds.Right;
		double horizontalLength = Math.Min(ArrowTailLength, useLeft ? leftSpace : rightSpace);
		double bendX = useLeft
			? Math.Max(0, attachX - horizontalLength)
			: Math.Min(_canvasWidth, attachX + horizontalLength);

		double topSpace = rectangleBounds.Top;
		double bottomSpace = Math.Max(0, _canvasHeight - rectangleBounds.Bottom);
		bool useUp = topSpace >= bottomSpace;
		double tipY = useUp
			? Math.Max(0, rectangleBounds.Top - Math.Min(ArrowTailLength, topSpace))
			: Math.Min(_canvasHeight, rectangleBounds.Bottom + Math.Min(ArrowTailLength, bottomSpace));

		return new Point(bendX, tipY);
	}

	private void UpdateArrow(Rect rectangleBounds)
	{
		Point tipPoint = _arrowTip;
		_arrowTip = tipPoint;
		Vector arrowDirection = GetArrowDirection(rectangleBounds, tipPoint, out Point attachPoint, out Point bendPoint);

		Point lineEndPoint = GetArrowLineEndPoint(tipPoint, bendPoint, attachPoint, arrowDirection);
		_arrowLine.Points = new PointCollection
		{
			attachPoint,
			bendPoint,
			lineEndPoint
		};

		UpdateArrowHead(tipPoint, arrowDirection);
		Canvas.SetLeft(_arrowTipHandle, tipPoint.X - ArrowResizeHandleSize / 2);
		Canvas.SetTop(_arrowTipHandle, tipPoint.Y - ArrowResizeHandleSize / 2);
	}

	private Vector GetArrowDirection(Rect rectangleBounds, Point tipPoint, out Point attachPoint, out Point bendPoint)
	{
		attachPoint = GetArrowAttachPoint(rectangleBounds, tipPoint, out ArrowAttachSide attachSide);
		bendPoint = GetArrowBendPoint(attachPoint, tipPoint, attachSide);
		Vector arrowDirection = tipPoint - bendPoint;
		if (arrowDirection.LengthSquared < 0.001)
		{
			arrowDirection = tipPoint - attachPoint;
		}

		if (arrowDirection.LengthSquared < 0.001)
		{
			arrowDirection = attachSide switch
			{
				ArrowAttachSide.Left => new Vector(-1, 0),
				ArrowAttachSide.Right => new Vector(1, 0),
				ArrowAttachSide.Top => new Vector(0, -1),
				_ => new Vector(0, 1)
			};
		}

		return arrowDirection;
	}

	private static Point GetArrowBendPoint(Point attachPoint, Point tipPoint, ArrowAttachSide attachSide)
	{
		return attachSide is ArrowAttachSide.Left or ArrowAttachSide.Right
			? new Point(attachPoint.X + (tipPoint.X - attachPoint.X) * ArrowBendDistanceRatio, attachPoint.Y)
			: new Point(attachPoint.X, attachPoint.Y + (tipPoint.Y - attachPoint.Y) * ArrowBendDistanceRatio);
	}

	private Point GetArrowLineEndPoint(Point tipPoint, Point bendPoint, Point attachPoint, Vector arrowDirection)
	{
		double tipSegmentLength = (tipPoint - bendPoint).Length;
		if (tipSegmentLength < 0.001)
		{
			tipSegmentLength = (tipPoint - attachPoint).Length;
		}

		double inset = Math.Min(_arrowHeadLength * ArrowLineEndHeadInsetRatio, Math.Max(_strokeThickness, tipSegmentLength * 0.8));
		arrowDirection.Normalize();
		return tipPoint - arrowDirection * inset;
	}

	private Point GetArrowAttachPoint(Rect rectangleBounds, Point tipPoint, out ArrowAttachSide attachSide)
	{
		double centerX = rectangleBounds.Left + rectangleBounds.Width / 2;
		double centerY = rectangleBounds.Top + rectangleBounds.Height / 2;
		double horizontalOffset = tipPoint.X - centerX;
		double verticalOffset = tipPoint.Y - centerY;
		bool isOutsideHorizontally = tipPoint.X < rectangleBounds.Left || tipPoint.X > rectangleBounds.Right;
		bool isOutsideVertically = tipPoint.Y < rectangleBounds.Top || tipPoint.Y > rectangleBounds.Bottom;

		// 同じ中心の正方形を基準に辺を選び、矩形の縦横比には影響されないようにする。
		bool useHorizontalSide = Math.Abs(horizontalOffset) >= Math.Abs(verticalOffset);
		// 一方向だけ枠の外にある場合は、その方向の辺から出して枠内への折り返しを防ぐ。
		if (isOutsideHorizontally != isOutsideVertically)
		{
			useHorizontalSide = isOutsideHorizontally;
		}

		if (useHorizontalSide)
		{
			attachSide = horizontalOffset <= 0 ? ArrowAttachSide.Left : ArrowAttachSide.Right;
		}
		else
		{
			attachSide = verticalOffset <= 0 ? ArrowAttachSide.Top : ArrowAttachSide.Bottom;
		}

		return attachSide switch
		{
			ArrowAttachSide.Left => new Point(rectangleBounds.Left, centerY),
			ArrowAttachSide.Right => new Point(rectangleBounds.Right, centerY),
			ArrowAttachSide.Top => new Point(centerX, rectangleBounds.Top),
			_ => new Point(centerX, rectangleBounds.Bottom)
		};
	}

	private static Rect ShiftRect(Rect bounds, double offsetX, double offsetY)
	{
		if (bounds.IsEmpty)
		{
			return bounds;
		}

		bounds.Offset(offsetX, offsetY);
		return bounds;
	}

	private static double CalculateArrowHeadLength(double strokeThickness)
	{
		return Math.Max(MinArrowHeadLength, strokeThickness * ArrowHeadLengthStrokeMultiplier);
	}

	private static double CalculateArrowHeadWidth(double strokeThickness)
	{
		return Math.Max(MinArrowHeadWidth, strokeThickness * ArrowHeadWidthStrokeMultiplier);
	}

	private void UpdateArrowHead(Point tipPoint, Vector direction)
	{
		direction.Normalize();
		Vector normal = new(-direction.Y, direction.X);
		Point baseCenter = tipPoint - direction * _arrowHeadLength;
		_arrowHead.Points = new PointCollection
		{
			tipPoint,
			baseCenter + normal * (_arrowHeadWidth / 2),
			baseCenter - normal * (_arrowHeadWidth / 2)
		};
	}

	private enum ArrowAttachSide
	{
		Left,
		Right,
		Top,
		Bottom
	}

	private enum ResizeHandleKind
	{
		TopLeft,
		TopRight,
		BottomLeft,
		BottomRight
	}
}
