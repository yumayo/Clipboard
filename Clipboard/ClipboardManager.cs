using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clipboard;

internal enum ClipboardDataType
{
	Image,
	Html,
	Rtf,
	Text,
	Unknown
}

public static class ClipboardManager
{
	private const int ForegroundRestoreTimeoutMilliseconds = 500;
	private const int ForegroundRestorePollIntervalMilliseconds = 20;
	private const int FocusRestoreTimeoutMilliseconds = 200;
	private const int WindowClassNameCapacity = 256;
	private const int ClipboardSetRetryCount = 20;
	private const int ClipboardSetRetryDelayMilliseconds = 25;
	private const int ClipboardOpenFailedErrorCode = unchecked((int)0x800401D0);
	private const int ClipboardReadRetryCount = 10;
	private const int ClipboardReadRetryDelayMilliseconds = 25;
	private const string ConsoleWindowClassName = "ConsoleWindowClass";
	private const string WindowsTerminalClassName = "CASCADIA_HOSTING_WINDOW_CLASS";
	private const string InternalClipboardFormat = "yumayo.Clipboard.InternalContent";
	private static ClipboardMonitorWindow? _monitorWindow;
	private static ClipboardHistoryWindow? _historyWindow;
	private static ClipboardImageGalleryWindow? _imageGalleryWindow;
	private static ClipboardPreviewWindow? _previewWindow;
	private static bool _isOpeningClipboardPreview;
	// 件数表示とマウスフックは、履歴保存を行うUIスレッドから独立した監視スレッドで操作する。
	private static ClipboardStackCountWindow? _stackCountWindow;
	private static readonly List<string> _stackedTexts = new();
	private static volatile bool _isStacking;
	private static uint _lastStackClipboardSequence;

	private static IntPtr _hookID = IntPtr.Zero;
	private static NativeMethods.LowLevelKeyboardProc? _proc;
	private static Thread? _hookThread;
	private static Dispatcher? _hookDispatcher;
	private static readonly ManualResetEventSlim _hookThreadReady = new(false);
	private static readonly object _hookLock = new();
	private static bool _winKeySuppressed = false;
	private static bool _winComboHandled = false;
	private static bool _swallowWinVKeyUp = false;
	private static bool _swallowWinCKeyUp = false;
	private static bool _swallowWinBKeyUp = false;
	private static bool _swallowWinFKeyUp = false;
	private static bool _swallowWinDKeyUp = false;
	private static int _suppressedWinKeyCode = 0;
	private static uint _hookThreadId = 0;
	private static int _historyConsumedKeyUpCode = 0;
	private static volatile bool _historyWindowVisible = false;
	private static volatile bool _imageGalleryWindowVisible = false;
	// Win+Dで一時的に無効にしている間は、Win+D以外のキーを横取りせず、履歴も記録しない。
	// キーボードフックはこの値で即座に動作を切り替え、ウィンドウやホットキーの後始末はUIスレッドで行う。
	private static volatile bool _isTemporarilyDisabled = false;
	// 有効に戻した時点のクリップボードは無効中にコピーした内容の可能性があるため、その内容は記録しない。
	// 変更通知の処理が遅れて有効化後に届いても、コピーした時点の状態で判断できるようシーケンス番号で比較する。
	private static volatile uint _clipboardSequenceAtEnable = 0;
	private static volatile bool _hasClipboardSequenceAtEnable = false;
	// 無効中にWindowsへ渡したWinキー。有効に戻した後も、離すまではWindowsへ渡し続ける。
	private static int _passedThroughWinKeyCode = 0;

	/// <summary>一時的な無効状態が変わったときにUIスレッドで通知する。引数は無効になったかどうか。</summary>
	public static event EventHandler<bool>? TemporarilyDisabledChanged;

	public static bool IsTemporarilyDisabled => _isTemporarilyDisabled;

	// 履歴保存キューのスレッドだけが読み書きする。リセットもキュー経由で行い、保存との順序を保つ。
	private static string _lastSavedContent = string.Empty;
	private static ClipboardHistorySaveQueue? _saveQueue;
	// これより時間がかかったコピーは、重くなる原因を調べられるよう内訳をログに残す。
	private const long SlowClipboardCaptureMilliseconds = 500;
	private static readonly TimeSpan SaveQueueStopTimeout = TimeSpan.FromSeconds(5);

	// ホットキー押下時に貼り付け先でフォーカスを持っていた子ウィンドウ。
	// 前面化だけではアプリによって別のペイン（ターミナル等）へフォーカスが戻るため、貼り付け前に復元する。
	private static IntPtr _targetFocusWindow = IntPtr.Zero;

	public static void Start()
	{
		_saveQueue = new ClipboardHistorySaveQueue();
		_monitorWindow = new ClipboardMonitorWindow();

		_proc = HookCallback;
		StartKeyboardHookThread();

		Logger.Debug("ClipboardManager: クリップボード監視とキーボードフックを開始しました。");
	}

	public static void Stop()
	{
		StopKeyboardHookThread();

		if (_monitorWindow != null)
		{
			_monitorWindow.Dispose();
			_monitorWindow = null;
			Logger.Debug("ClipboardManager: クリップボード監視とキーボードフックを停止しました。");
		}

		if (_historyWindow != null)
		{
			_historyWindowVisible = false;
			_historyWindow.CloseWindow();
			_historyWindow = null;
		}

		if (_imageGalleryWindow != null)
		{
			_imageGalleryWindowVisible = false;
			_imageGalleryWindow.CloseWindow();
			_imageGalleryWindow = null;
		}

		_previewWindow?.Close();
		_previewWindow = null;
		EndStacking();

		_saveQueue?.Stop(SaveQueueStopTimeout);
		_saveQueue = null;
	}

	public static string GetSaveDirectoryPath()
	{
		return ClipboardSettings.ApplicationDirectoryPath;
	}

	public static void ShowHistoryWindow()
	{
		ShowHistoryFromHotKey();
	}

	/// <summary>メモリ不足で描画に失敗したときに、履歴とギャラリーを閉じて画像を手放す。UIスレッドから呼び出す。</summary>
	public static void ReleaseImageMemory()
	{
		// 閉じる処理の描画でも失敗することがあるため、一方の失敗で残りを中断しない。
		TryRelease(() => _imageGalleryWindow?.HideFromKeyboard());
		TryRelease(() => _imageGalleryWindow?.ReleaseHiddenContent());
		TryRelease(() => _historyWindow?.HideFromKeyboard());
		TryRelease(() => _historyWindow?.ReleaseHiddenContent(force: true));
		// 画像のメモリはGCで参照が切れた後に解放されるため、すぐに回収する。
		GC.Collect();

		static void TryRelease(Action action)
		{
			try
			{
				action();
			}
			catch (Exception ex)
			{
				Logger.Error(ex, "ClipboardManager: メモリ不足時の画像の解放に失敗しました。");
			}
		}
	}

	/// <summary>一時的な無効状態を切り替える。タスクトレイのメニューなど、UIスレッドから呼び出す。</summary>
	public static void SetTemporarilyDisabled(bool disabled)
	{
		if (_isTemporarilyDisabled == disabled)
		{
			return;
		}

		UpdateTemporarilyDisabledFlag(disabled);
		DispatchToUi(() => ApplyTemporarilyDisabledState(disabled));
	}

	private static void ToggleTemporarilyDisabledFromHotKey()
	{
		bool disabled = !_isTemporarilyDisabled;
		UpdateTemporarilyDisabledFlag(disabled);
		DispatchToUi(() => ApplyTemporarilyDisabledState(disabled));
	}

	private static void UpdateTemporarilyDisabledFlag(bool disabled)
	{
		if (!disabled)
		{
			// フラグを戻す前に記録し、有効化直後に処理される変更通知でも無効中の内容を保存しないようにする。
			_clipboardSequenceAtEnable = NativeMethods.GetClipboardSequenceNumber();
			_hasClipboardSequenceAtEnable = true;
		}

		_isTemporarilyDisabled = disabled;
	}

	private static bool IsClipboardRecordingSuppressed(uint sequence)
	{
		return _isTemporarilyDisabled ||
			(_hasClipboardSequenceAtEnable && sequence == _clipboardSequenceAtEnable);
	}

	private static void ApplyTemporarilyDisabledState(bool disabled)
	{
		// 連続して切り替えた場合は、古い通知を捨てて最新の状態だけを反映する。
		if (_isTemporarilyDisabled != disabled || _monitorWindow == null)
		{
			return;
		}

		if (disabled)
		{
			EndStacking();
			_historyWindow?.HideFromKeyboard();
			_imageGalleryWindow?.HideFromKeyboard();
			_previewWindow?.Close();
		}
		else
		{
			// 無効中のコピーと同じ内容を再コピーした場合も、有効化後の履歴に残す。
			ResetLastSavedContent();
		}

		_monitorWindow.SetHotKeysEnabled(!disabled);
		Logger.Info($"ClipboardManager: 一時的な無効状態を変更しました。Disabled={disabled}");
		TemporarilyDisabledChanged?.Invoke(null, disabled);
	}

	public static bool PasteHistoryEntry(long historyId, IntPtr targetWindow, bool preferPlainTextPaste = false)
	{
		try
		{
			ClipboardStoredContent? content = ClipboardDatabase.LoadContent(historyId);
			if (content == null)
			{
				Logger.Warning($"ClipboardManager: 履歴が見つかりません: Id={historyId}");
				return false;
			}

			bool useConsolePaste = preferPlainTextPaste || IsConsoleLikeWindow(targetWindow);
			RestoreClipboardFromContent(content, useConsolePaste);
			PasteToTargetWindow(targetWindow, useConsolePaste);
			return true;
		}
		catch (Exception ex)
		{
			Logger.Error(ex, $"ClipboardManager: 履歴の貼り付けに失敗しました: Id={historyId}");
			MessageBox.Show("履歴の貼り付けに失敗しました。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
			return false;
		}
	}

	internal static bool PasteHistoryEntryAsTableText(
		long historyId,
		IntPtr targetWindow,
		ClipboardTableTextFormat format,
		bool preferPlainTextPaste = false)
	{
		try
		{
			string? sourceText = ClipboardDatabase.LoadTableTextSource(historyId);
			if (sourceText == null)
			{
				Logger.Warning($"ClipboardManager: 表形式へ変換できる文字列がない履歴です: Id={historyId}");
				return false;
			}

			string convertedText = ClipboardTableTextConverter.Convert(sourceText, format);
			bool useConsolePaste = preferPlainTextPaste || IsConsoleLikeWindow(targetWindow);
			SetClipboardText(convertedText);
			PasteToTargetWindow(targetWindow, useConsolePaste);
			return true;
		}
		catch (Exception ex)
		{
			Logger.Error(ex, $"ClipboardManager: 履歴の表形式貼り付けに失敗しました: Id={historyId} Format={format}");
			MessageBox.Show("表形式で貼り付けできませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
			return false;
		}
	}

	internal static void CopyImageToClipboard(BitmapSource image)
	{
		var dataObject = new DataObject();
		dataObject.SetImage(image);
		SetClipboardWithRetry(dataObject, "Image");
	}

	internal static void CopyPaintedImageToClipboard(long historyId, BitmapSource image, string paintStateJson)
	{
		byte[] bytes = ImagePaintImageFactory.EncodePng(image);
		ClipboardDatabase.UpdatePaintImageHistory(historyId, bytes, paintStateJson);
		// 元の内容を再び外部でコピーした場合は、更新前の内容との重複扱いにしない。
		ResetLastSavedContent();
		CopyImageToClipboard(image);
		Logger.Info($"ClipboardManager: 元の画像履歴の編集内容を更新しました。Id={historyId} Size={bytes.Length}");
	}

	internal static void SavePaintedVideoFrame(long historyId, TimeSpan position, BitmapSource image, string paintStateJson, bool copyToClipboard)
	{
		ClipboardDatabase.SaveVideoFrameEdit(historyId, position, ImagePaintImageFactory.EncodePng(image), paintStateJson);
		if (copyToClipboard) CopyImageToClipboard(image);
		Logger.Info($"ClipboardManager: 動画のコマを画像として保存しました。Id={historyId} Position={position}");
	}

	private static IntPtr SetHook(NativeMethods.LowLevelKeyboardProc proc)
	{
		using var curProcess = Process.GetCurrentProcess();
		using var curModule = curProcess.MainModule;
		return NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, proc, NativeMethods.GetModuleHandle(curModule?.ModuleName), 0);
	}

	private static void StartKeyboardHookThread()
	{
		if (_hookThread != null)
		{
			return;
		}

		_hookThreadReady.Reset();
		_hookThread = new Thread(KeyboardHookThreadMain)
		{
			IsBackground = true,
			Name = "Clipboard Keyboard Hook"
		};
		_hookThread.SetApartmentState(ApartmentState.STA);
		_hookThread.Start();

		if (!_hookThreadReady.Wait(TimeSpan.FromSeconds(3)))
		{
			Logger.Warning("ClipboardManager: キーボードフックスレッドの開始がタイムアウトしました。");
		}
	}

	private static void StopKeyboardHookThread()
	{
		_hookDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);

		uint hookThreadId = _hookThreadId;
		if (hookThreadId != 0 &&
			!NativeMethods.PostThreadMessage(hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero))
		{
			Logger.Warning($"ClipboardManager: キーボードフックスレッドの終了通知に失敗しました。Win32Error={Marshal.GetLastWin32Error()}");
		}

		if (_hookThread is { IsAlive: true } hookThread && !hookThread.Join(TimeSpan.FromSeconds(2)))
		{
			Logger.Warning("ClipboardManager: キーボードフックスレッドが時間内に終了しませんでした。");
		}

		lock (_hookLock)
		{
			if (_hookID != IntPtr.Zero)
			{
				NativeMethods.UnhookWindowsHookEx(_hookID);
				_hookID = IntPtr.Zero;
			}
		}

		_hookThread = null;
		_hookDispatcher = null;
		_hookThreadId = 0;
		_hookThreadReady.Reset();
		ResetSuppressedWindowsKeyState();
		_swallowWinVKeyUp = false;
		_swallowWinCKeyUp = false;
		_swallowWinBKeyUp = false;
		_swallowWinFKeyUp = false;
		_swallowWinDKeyUp = false;
		_passedThroughWinKeyCode = 0;
	}

	private static void KeyboardHookThreadMain()
	{
		_hookThreadId = NativeMethods.GetCurrentThreadId();
		NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
		_hookDispatcher = Dispatcher.CurrentDispatcher;
		_hookDispatcher.UnhandledException += HookDispatcher_UnhandledException;

		IntPtr hookID = _proc == null ? IntPtr.Zero : SetHook(_proc);
		lock (_hookLock)
		{
			_hookID = hookID;
		}

		if (hookID == IntPtr.Zero)
		{
			Logger.Warning($"ClipboardManager: キーボードフックの設定に失敗しました。Win32Error={Marshal.GetLastWin32Error()}");
		}

		_hookThreadReady.Set();

		try
		{
			Dispatcher.Run();
		}
		finally
		{
			try
			{
				_stackCountWindow?.Close();
			}
			catch (Exception ex)
			{
				Logger.Error(ex, "ClipboardManager: 積み上げ件数の表示を終了できませんでした。");
			}
			_stackCountWindow = null;

			lock (_hookLock)
			{
				if (_hookID != IntPtr.Zero)
				{
					NativeMethods.UnhookWindowsHookEx(_hookID);
					_hookID = IntPtr.Zero;
				}
			}

			_hookThreadId = 0;
			_hookDispatcher = null;
			ResetSuppressedWindowsKeyState();
			_swallowWinVKeyUp = false;
			_swallowWinCKeyUp = false;
			_swallowWinBKeyUp = false;
			_swallowWinFKeyUp = false;
			_swallowWinDKeyUp = false;
			_passedThroughWinKeyCode = 0;
		}
	}

	private static void HookDispatcher_UnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
	{
		// このスレッドでは積み上げ件数も描画しており、ApplicationのDispatcherUnhandledExceptionは届かない。
		// 件数表示の描画に失敗しても、アプリとキーボードフックは動かし続ける。
		e.Handled = true;
		Logger.Error(e.Exception, "ClipboardManager: キーボードフックスレッドで未処理例外が発生しました。");

		// 失敗した件数表示は破棄し、次に件数が変わったときに作り直す。
		ClipboardStackCountWindow? window = _stackCountWindow;
		_stackCountWindow = null;
		try
		{
			window?.Close();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: 積み上げ件数の表示を終了できませんでした。");
		}
	}

	private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
	{
		if (nCode >= 0)
		{
			var keyboard = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
			if ((keyboard.Flags & NativeMethods.LLKHF_INJECTED) != 0)
			{
				return NativeMethods.CallNextHookEx(_hookID, nCode, wParam, lParam);
			}

			int vkCode = keyboard.VkCode;
			bool isKeyDown = wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN;
			bool isKeyUp = wParam == (IntPtr)NativeMethods.WM_KEYUP || wParam == (IntPtr)NativeMethods.WM_SYSKEYUP;
			bool isWindowsKey = IsWindowsKey(vkCode);

			// Winを先に離しても、消費したキーはキーアップまでリピートを背後へ渡さない。
			if (isKeyDown && ((vkCode == NativeMethods.VK_V && _swallowWinVKeyUp) ||
				(vkCode == NativeMethods.VK_C && _swallowWinCKeyUp) ||
				(vkCode == NativeMethods.VK_B && _swallowWinBKeyUp) ||
				(vkCode == NativeMethods.VK_F && _swallowWinFKeyUp) ||
				(vkCode == NativeMethods.VK_D && _swallowWinDKeyUp)))
			{
				return (IntPtr)1;
			}

			bool isTemporarilyDisabled = _isTemporarilyDisabled;

			// 積み上げ中のCtrl+Vは、元のVを渡さずに積み上げた内容を連結して貼り付ける。
			if (isKeyDown && !isTemporarilyDisabled && _isStacking && vkCode == NativeMethods.VK_V && !_swallowWinVKeyUp &&
				IsKeyDown(NativeMethods.VK_CONTROL) && !IsKeyDown(NativeMethods.VK_SHIFT) &&
				!IsKeyDown(NativeMethods.VK_MENU) && !_winKeySuppressed && !IsPhysicalWindowsKeyDown())
			{
				_swallowWinVKeyUp = true;
				HandleCtrlVFromHook();
				return (IntPtr)1;
			}

			if (TryHandleVisibleWindowKey(vkCode, isKeyDown, isKeyUp, isTemporarilyDisabled))
			{
				return (IntPtr)1;
			}

			if (isKeyDown)
			{
				if (IsWindowsComboKey(vkCode, isTemporarilyDisabled) && (_winKeySuppressed || IsPhysicalWindowsKeyDown()) &&
					!IsKeyDown(NativeMethods.VK_CONTROL) && !IsKeyDown(NativeMethods.VK_SHIFT) && !IsKeyDown(NativeMethods.VK_MENU))
				{
					bool shouldHandleCombo = vkCode switch
					{
						NativeMethods.VK_C => !_swallowWinCKeyUp,
						NativeMethods.VK_B => !_swallowWinBKeyUp,
						NativeMethods.VK_F => !_swallowWinFKeyUp,
						NativeMethods.VK_D => !_swallowWinDKeyUp,
						_ => !_swallowWinVKeyUp
					};
					if (shouldHandleCombo)
					{
						if (vkCode == NativeMethods.VK_C)
						{
							_swallowWinCKeyUp = true;
						}
						else if (vkCode == NativeMethods.VK_B)
						{
							_swallowWinBKeyUp = true;
						}
						else if (vkCode == NativeMethods.VK_F)
						{
							_swallowWinFKeyUp = true;
						}
						else if (vkCode == NativeMethods.VK_D)
						{
							_swallowWinDKeyUp = true;
						}
						else
						{
							_swallowWinVKeyUp = true;
						}

						_winComboHandled = true;
						if (!_winKeySuppressed)
						{
							NeutralizeWindowsKey();
						}

						if (vkCode == NativeMethods.VK_C)
						{
							StartStackingFromHotKey();
						}
						else if (vkCode == NativeMethods.VK_B)
						{
							ShowImageGalleryFromHotKey();
						}
						else if (vkCode == NativeMethods.VK_F)
						{
							ShowClipboardPreviewFromHotKey();
						}
						else if (vkCode == NativeMethods.VK_D)
						{
							ToggleTemporarilyDisabledFromHotKey();
						}
						else
						{
							HandleWinVFromHotKey();
						}
					}

					return (IntPtr)1;
				}

				// 無効中に押し始めたWinは、有効に戻した後のキーリピートも含めて離すまでWindowsへ渡す。
				if (isWindowsKey && !_winKeySuppressed && (isTemporarilyDisabled || vkCode == _passedThroughWinKeyCode))
				{
					_passedThroughWinKeyCode = vkCode;
					return NativeMethods.CallNextHookEx(_hookID, nCode, wParam, lParam);
				}

				// 有効中に押し始めたWinは、無効に切り替えた後も離すまで抑止を続ける。
				if (isWindowsKey)
				{
					if (!_winKeySuppressed)
					{
						_winKeySuppressed = true;
						_winComboHandled = false;
						_suppressedWinKeyCode = vkCode;
					}

					return (IntPtr)1;
				}
				else if (_winKeySuppressed)
				{
					ReplaySuppressedWindowsKeyDown();
				}
			}
			else if (isKeyUp)
			{
				if (isWindowsKey)
				{
					if (vkCode == _passedThroughWinKeyCode)
					{
						_passedThroughWinKeyCode = 0;
					}

					if (_winKeySuppressed && vkCode == _suppressedWinKeyCode)
					{
						bool shouldOpenStart = !_winComboHandled;
						ResetSuppressedWindowsKeyState();
						if (shouldOpenStart)
						{
							SendKeyPress(vkCode);
						}

						return (IntPtr)1;
					}
				}
				else if (vkCode == NativeMethods.VK_V && _swallowWinVKeyUp)
				{
					_swallowWinVKeyUp = false;
					return (IntPtr)1;
				}
				else if (vkCode == NativeMethods.VK_C && _swallowWinCKeyUp)
				{
					_swallowWinCKeyUp = false;
					return (IntPtr)1;
				}
				else if (vkCode == NativeMethods.VK_B && _swallowWinBKeyUp)
				{
					_swallowWinBKeyUp = false;
					return (IntPtr)1;
				}
				else if (vkCode == NativeMethods.VK_F && _swallowWinFKeyUp)
				{
					_swallowWinFKeyUp = false;
					return (IntPtr)1;
				}
				else if (vkCode == NativeMethods.VK_D && _swallowWinDKeyUp)
				{
					_swallowWinDKeyUp = false;
					return (IntPtr)1;
				}
			}
		}

		return NativeMethods.CallNextHookEx(_hookID, nCode, wParam, lParam);
	}

	public static void SaveClipboardToDatabase()
	{
		try
		{
			CaptureAndSaveClipboard();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: クリップボードの保存中にエラーが発生しました。");
		}
	}

	private static void CaptureAndSaveClipboard()
	{
		// クリップボードの読み取りはUIスレッド（STA）で行い、重い保存処理は保存キューへ回す。
		var stopwatch = Stopwatch.StartNew();
		if (_isTemporarilyDisabled)
		{
			return;
		}

		var (sequence, bytes, kind, plainText) = ReadClipboardSnapshot();
		long readMilliseconds = stopwatch.ElapsedMilliseconds;
		// 読み取り中に無効へ切り替えた場合や、無効中にコピーした内容のままの場合は記録しない。
		if (IsClipboardRecordingSuppressed(sequence))
		{
			return;
		}

		if (bytes.Length == 0 || kind == ClipboardHistoryKind.Unknown)
		{
			return;
		}

		// スナップ数は履歴の重複除外と独立させ、同じ内容の再コピーも数える。
		if (_isStacking && sequence != _lastStackClipboardSequence)
		{
			_lastStackClipboardSequence = sequence;
			if (kind is ClipboardHistoryKind.Text or ClipboardHistoryKind.Html or ClipboardHistoryKind.Rtf)
			{
				string text = plainText ?? (kind switch
				{
					ClipboardHistoryKind.Html => FallbackConvertHtmlToPlainText(Encoding.UTF8.GetString(bytes)),
					ClipboardHistoryKind.Rtf => FallbackConvertRtfToPlainText(Encoding.UTF8.GetString(bytes)),
					_ => Encoding.UTF8.GetString(bytes)
				});
				if (text.Length > 0)
				{
					_stackedTexts.Add(text);
					UpdateStackCount();
				}
			}
		}

		long uiMilliseconds = stopwatch.ElapsedMilliseconds;
		if (uiMilliseconds >= SlowClipboardCaptureMilliseconds)
		{
			Logger.Warning($"ClipboardManager: クリップボードの読み取りに時間がかかりました。Kind={kind} Size={bytes.Length} PlainTextLength={plainText?.Length ?? 0} ReadMs={readMilliseconds} TotalUiMs={uiMilliseconds}");
		}

		ClipboardHistorySaveQueue? saveQueue = _saveQueue;
		if (saveQueue == null)
		{
			return;
		}

		long enqueuedTimestamp = Stopwatch.GetTimestamp();
		long pendingByteCount = bytes.LongLength + (plainText?.Length ?? 0) * (long)sizeof(char);
		if (!saveQueue.TryEnqueue(() => SaveCapturedClipboard(bytes, kind, plainText, enqueuedTimestamp), pendingByteCount))
		{
			Logger.Warning($"ClipboardManager: 履歴の保存待ちが多すぎるか保存を終了しているため、このコピーは履歴に保存しません。Kind={kind} Size={bytes.Length}");
		}
	}

	private static void SaveCapturedClipboard(byte[] bytes, ClipboardHistoryKind kind, string? plainText, long enqueuedTimestamp)
	{
		long waitMilliseconds = (long)Stopwatch.GetElapsedTime(enqueuedTimestamp).TotalMilliseconds;
		var stopwatch = Stopwatch.StartNew();
		string currentContent = CalculateClipboardContentHash(kind, bytes, plainText);
		long hashMilliseconds = stopwatch.ElapsedMilliseconds;
		if (currentContent == _lastSavedContent)
		{
			Logger.Debug("ClipboardManager: 前回保存した内容と同じのため、保存をスキップします。");
			return;
		}

		if (kind == ClipboardHistoryKind.Video)
		{
			foreach (string path in ClipboardVideoFiles.Decode(bytes))
			{
				byte[] videoReference = ClipboardVideoFiles.Encode(new[] { path });
				ClipboardDatabase.InsertHistory(kind, videoReference,
					CalculateClipboardContentHash(kind, videoReference, null), DateTime.Now);
			}
		}
		else
		{
			ClipboardDatabase.InsertHistory(kind, bytes, currentContent, DateTime.Now, plainText: plainText);
		}
		_lastSavedContent = currentContent;

		long totalMilliseconds = stopwatch.ElapsedMilliseconds;
		string message = $"ClipboardManager: クリップボードの内容をDBに保存しました。Kind={kind} Size={bytes.Length} PlainTextLength={plainText?.Length ?? 0}";
		if (waitMilliseconds + totalMilliseconds >= SlowClipboardCaptureMilliseconds)
		{
			// QueueWaitMsが大きい場合は前の保存、InsertMsが大きい場合はDBのロック待ちか画像処理が原因。
			Logger.Warning($"{message} 保存に時間がかかりました。QueueWaitMs={waitMilliseconds} HashMs={hashMilliseconds} InsertMs={totalMilliseconds - hashMilliseconds}");
		}
		else
		{
			Logger.Info(message);
		}
	}

	private static void ResetLastSavedContent()
	{
		// 保存待ちの履歴より後にリセットされるよう、保存キューで実行する。
		if (_saveQueue?.TryEnqueueControl(() => _lastSavedContent = string.Empty) != true)
		{
			// 保存キューが止まっている、または混み合って追加できない場合のみ直接リセットする。
			Logger.Warning("ClipboardManager: 保存キューに追加できないため、重複判定を直接リセットします。");
			_lastSavedContent = string.Empty;
		}
	}

	private static (uint sequence, byte[] bytes, ClipboardHistoryKind kind, string? plainText) ReadClipboardSnapshot()
	{
		for (int attempt = 0; attempt < ClipboardReadRetryCount; attempt++)
		{
			try
			{
				uint sequence = NativeMethods.GetClipboardSequenceNumber();
				if (System.Windows.Clipboard.ContainsData(InternalClipboardFormat))
				{
					Logger.Debug("ClipboardManager: Clipboardが書き込んだ内容のため、保存をスキップしました。");
					return (sequence, Array.Empty<byte>(), ClipboardHistoryKind.Unknown, null);
				}

				var (bytes, kind, plainText) = GetClipboardContent();
				if (sequence == NativeMethods.GetClipboardSequenceNumber())
				{
					return (sequence, bytes, kind, plainText);
				}
			}
			catch (ExternalException ex) when (IsClipboardOpenFailure(ex) && attempt < ClipboardReadRetryCount - 1)
			{
				// コピー元がクリップボードを使用中の場合は、解放を待って読み直す。
			}

			if (attempt < ClipboardReadRetryCount - 1)
			{
				Thread.Sleep(ClipboardReadRetryDelayMilliseconds);
			}
		}

		throw new InvalidOperationException("クリップボードの内容が更新されたため読み取れませんでした。");
	}

	private static ClipboardDataType GetClipboardDataType()
	{
		if (System.Windows.Clipboard.ContainsImage())
		{
			return ClipboardDataType.Image;
		}
		else if (System.Windows.Clipboard.ContainsData(DataFormats.Html))
		{
			return ClipboardDataType.Html;
		}
		else if (System.Windows.Clipboard.ContainsData(DataFormats.Rtf))
		{
			return ClipboardDataType.Rtf;
		}
		else if (System.Windows.Clipboard.ContainsText())
		{
			return ClipboardDataType.Text;
		}

		return ClipboardDataType.Unknown;
	}

	private static (byte[] bytes, ClipboardHistoryKind kind, string? plainText) GetClipboardContent()
	{
		if (System.Windows.Clipboard.ContainsFileDropList())
		{
			string[] videoPaths = ClipboardVideoFiles.Filter(System.Windows.Clipboard.GetFileDropList().Cast<string>());
			if (videoPaths.Length > 0)
			{
				return (ClipboardVideoFiles.Encode(videoPaths), ClipboardHistoryKind.Video, null);
			}
		}

		ClipboardDataType dataType = GetClipboardDataType();
		string? plainText = GetClipboardPlainText();

		switch (dataType)
		{
			case ClipboardDataType.Image:
				BitmapSource? image = System.Windows.Clipboard.GetImage();
				if (image != null)
				{
					return (ImagePaintImageFactory.EncodePng(image), ClipboardHistoryKind.Image, plainText);
				}
				break;

			case ClipboardDataType.Html:
				if (GetClipboardStringData(DataFormats.Html) is { } htmlData)
				{
					return (Encoding.UTF8.GetBytes(htmlData), ClipboardHistoryKind.Html, plainText);
				}
				break;

			case ClipboardDataType.Rtf:
				if (GetClipboardStringData(DataFormats.Rtf) is { } rtfData)
				{
					return (Encoding.UTF8.GetBytes(rtfData), ClipboardHistoryKind.Rtf, plainText);
				}
				break;

			case ClipboardDataType.Text:
				string text = plainText ?? System.Windows.Clipboard.GetText();
				return (Encoding.UTF8.GetBytes(text), ClipboardHistoryKind.Text, text);
		}

		if (plainText != null)
		{
			return (Encoding.UTF8.GetBytes(plainText), ClipboardHistoryKind.Text, plainText);
		}

		return (Array.Empty<byte>(), ClipboardHistoryKind.Unknown, null);
	}

	private static string? GetClipboardStringData(string format)
	{
		return System.Windows.Clipboard.GetData(format) as string;
	}

	private static string? GetClipboardPlainText()
	{
		if (System.Windows.Clipboard.ContainsText(TextDataFormat.UnicodeText))
		{
			return NormalizeEmptyPlainText(System.Windows.Clipboard.GetText(TextDataFormat.UnicodeText));
		}

		return System.Windows.Clipboard.ContainsText()
			? NormalizeEmptyPlainText(System.Windows.Clipboard.GetText())
			: null;
	}

	private static string? NormalizeEmptyPlainText(string text)
	{
		return text.Length == 0 ? null : text;
	}

	private static string CalculateClipboardContentHash(ClipboardHistoryKind kind, byte[] bytes, string? plainText)
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write((int)kind);
			writer.Write(bytes.Length);
			writer.Write(bytes);
			writer.Write(plainText != null);
			if (plainText != null)
			{
				byte[] plainTextBytes = Encoding.UTF8.GetBytes(plainText);
				writer.Write(plainTextBytes.Length);
				writer.Write(plainTextBytes);
			}
		}

		return ClipboardContentHash.CalculateSha256(stream.ToArray());
	}

	private static void ShowHistoryFromHotKey()
	{
		IntPtr targetWindow = NativeMethods.GetForegroundWindow();
		_targetFocusWindow = GetFocusedWindow(targetWindow);
		Logger.Debug($"ClipboardManager: Win+V 対象ウィンドウを取得しました。TargetWindow={FormatHandle(targetWindow)}");
		DispatchToUi(() => ShowHistoryWindow(targetWindow));
	}

	private static void StartStackingFromHotKey()
	{
		uint sequence = NativeMethods.GetClipboardSequenceNumber();
		DispatchToUi(() =>
		{
			if (_isStacking)
			{
				return;
			}

			_stackedTexts.Clear();
			_lastStackClipboardSequence = sequence;
			_isStacking = true;
			UpdateStackCount();
			Logger.Debug("ClipboardManager: クリップボードの積み上げを開始しました。");
		});
	}

	private static void HandleWinVFromHotKey()
	{
		IntPtr targetWindow = NativeMethods.GetForegroundWindow();
		_targetFocusWindow = GetFocusedWindow(targetWindow);
		DispatchToUi(() =>
		{
			if (!_isStacking)
			{
				ShowHistoryWindow(targetWindow);
				return;
			}

			PasteStackedTexts(targetWindow, () => PasteToTargetWindow(targetWindow, IsConsoleLikeWindow(targetWindow)), pasteWhenEmpty: false);
		});
	}

	private static void HandleCtrlVFromHook()
	{
		IntPtr targetWindow = NativeMethods.GetForegroundWindow();
		DispatchToUi(() =>
		{
			if (!_isStacking)
			{
				// 積み上げが既に終わっていれば、通常のCtrl+Vとして貼り付ける。
				SendCtrlVPaste();
				return;
			}

			PasteStackedTexts(targetWindow, SendCtrlVPaste, pasteWhenEmpty: true);
		});
	}

	private static void SendCtrlVPaste()
	{
		// Ctrlを押したままなら利用者のCtrlを解放しないよう、Vだけを送る。
		if (IsKeyDown(NativeMethods.VK_CONTROL))
		{
			SendInput(new[]
			{
				CreateKeyInput(NativeMethods.VK_V, false),
				CreateKeyInput(NativeMethods.VK_V, true)
			}, "paste key");
			return;
		}

		SendKeyCombination(NativeMethods.VK_CONTROL, NativeMethods.VK_V);
	}

	private static void PasteStackedTexts(IntPtr targetWindow, Action paste, bool pasteWhenEmpty)
	{
		try
		{
			// 直前のコピーの変更通知より先に貼り付けキーが届いても、最後の内容を含める。
			if (NativeMethods.GetClipboardSequenceNumber() != _lastStackClipboardSequence)
			{
				CaptureAndSaveClipboard();
			}
			int count = _stackedTexts.Count;
			if (count == 0)
			{
				EndStacking();
				// Ctrl+Vで積み上げが空なら、押されたキーどおり現在の内容を貼り付ける。
				if (pasteWhenEmpty)
				{
					paste();
				}
				return;
			}

			if (targetWindow == IntPtr.Zero || !NativeMethods.IsWindow(targetWindow))
			{
				Logger.Warning("ClipboardManager: 積み上げの貼り付け先が見つからないため、積み上げを継続します。");
				return;
			}

			string text = string.Join(ClipboardSettings.ConcatenationSeparator, _stackedTexts);
			SetClipboardText(text);
			EndStacking();
			paste();
			Logger.Debug($"ClipboardManager: 積み上げた内容を結合して貼り付けました。Count={count}");
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: 積み上げた内容の貼り付けに失敗しました。");
			MessageBox.Show("積み上げた内容の貼り付けに失敗しました。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private static void EndStacking()
	{
		_isStacking = false;
		_stackedTexts.Clear();
		// 透明ウィンドウを非表示にして再利用すると、再表示時に前回の件数が描画されたまま残ることがある。
		// 積み上げごとに件数表示を作り直し、開始時は必ず0件から表示する。
		DispatchStackCountAction(() =>
		{
			ClipboardStackCountWindow? window = _stackCountWindow;
			_stackCountWindow = null;
			window?.Close();
		});
	}

	private static void UpdateStackCount()
	{
		int count = _stackedTexts.Count;
		DispatchStackCountAction(() =>
		{
			_stackCountWindow ??= new ClipboardStackCountWindow();
			_stackCountWindow.ShowCount(count);
		});
	}

	private static void DispatchStackCountAction(Action action)
	{
		Dispatcher? dispatcher = _hookDispatcher;
		if (dispatcher == null || dispatcher.HasShutdownStarted)
		{
			return;
		}

		try
		{
			dispatcher.BeginInvoke(() =>
			{
				try
				{
					action();
				}
				catch (Exception ex)
				{
					Logger.Error(ex, "ClipboardManager: 積み上げ件数の表示を更新できませんでした。");
				}
			});
		}
		catch (InvalidOperationException ex)
		{
			Logger.Error(ex, "ClipboardManager: 積み上げ件数の表示スレッドへ通知できませんでした。");
		}
	}

	private static void ShowImageGalleryFromHotKey()
	{
		IntPtr targetWindow = NativeMethods.GetForegroundWindow();
		_targetFocusWindow = GetFocusedWindow(targetWindow);
		Logger.Debug($"ClipboardManager: Win+B 対象ウィンドウを取得しました。TargetWindow={FormatHandle(targetWindow)}");
		DispatchToUi(() => ShowImageGalleryWindow(targetWindow));
	}

	private static void ShowClipboardPreviewFromHotKey()
	{
		DispatchToUi(() => _ = ShowClipboardPreviewWindowAsync());
	}

	private static async Task ShowClipboardPreviewWindowAsync()
	{
		if (_isOpeningClipboardPreview)
		{
			return;
		}

		_isOpeningClipboardPreview = true;
		try
		{
			var (bytes, kind, plainText) = await ReadClipboardForPreviewAsync();
			if (_monitorWindow == null)
			{
				return;
			}

			ShowClipboardPreviewContent(bytes, kind, plainText);
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: クリップボードのプレビューを表示できませんでした。");
			MessageBox.Show("クリップボードの内容を表示できませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			_isOpeningClipboardPreview = false;
		}
	}

	private static async Task<(byte[] bytes, ClipboardHistoryKind kind, string? plainText)> ReadClipboardForPreviewAsync()
	{
		for (int attempt = 0; ; attempt++)
		{
			try
			{
				var content = GetClipboardContent();
				if (content.kind == ClipboardHistoryKind.Unknown && System.Windows.Clipboard.ContainsFileDropList())
				{
					string paths = string.Join(Environment.NewLine, System.Windows.Clipboard.GetFileDropList().Cast<string>());
					return (Encoding.UTF8.GetBytes(paths), ClipboardHistoryKind.Text, paths);
				}

				return content;
			}
			catch (ExternalException ex) when (ex.HResult == ClipboardOpenFailedErrorCode && attempt < ClipboardReadRetryCount - 1)
			{
				await Task.Delay(ClipboardReadRetryDelayMilliseconds);
			}
		}
	}

	internal static void ShowVideoPreview(byte[] content)
	{
		ShowClipboardPreviewContent(content, ClipboardHistoryKind.Video, null);
	}

	private static void ShowClipboardPreviewContent(byte[] bytes, ClipboardHistoryKind kind, string? plainText)
	{
		_historyWindow?.HideFromKeyboard();
		_imageGalleryWindow?.HideFromKeyboard();
		if (_previewWindow == null)
		{
			_previewWindow = new ClipboardPreviewWindow();
			_previewWindow.Closed += (_, _) => _previewWindow = null;
		}
		_previewWindow.ShowContent(bytes, kind, plainText);
		UpdatePreviewWindowTopmost();
	}

	private static void DispatchToUi(Action action)
	{
		Dispatcher? dispatcher = Application.Current?.Dispatcher;
		if (dispatcher == null || dispatcher.CheckAccess())
		{
			action();
			return;
		}

		dispatcher.BeginInvoke(action);
	}

	private static string FormatHandle(IntPtr handle)
	{
		return $"0x{handle.ToInt64():X}";
	}

	private static void ShowHistoryWindow(IntPtr targetWindow)
	{
		try
		{
			if (_imageGalleryWindow?.IsVisible == true)
			{
				_imageGalleryWindow.HideFromKeyboard();
			}

			if (_historyWindow == null || _historyWindow.IsClosed)
			{
				_historyWindow = new ClipboardHistoryWindow();
				_historyWindow.VisibleStateChanged += isVisible =>
				{
					_historyWindowVisible = isVisible;
					UpdatePreviewWindowTopmost();
				};
			}

			if (_previewWindow?.IsVisible == true)
			{
				_previewWindow.Topmost = false;
			}

			_historyWindow.ShowHistory(targetWindow);
			_historyWindowVisible = _historyWindow.IsVisible;
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: 履歴画面を開けませんでした。");
			MessageBox.Show("履歴画面を開けませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			UpdatePreviewWindowTopmost();
		}
	}

	private static void ShowImageGalleryWindow(IntPtr targetWindow)
	{
		try
		{
			if (_historyWindow?.IsVisible == true)
			{
				_historyWindow.HideFromKeyboard();
			}

			if (_imageGalleryWindow == null || _imageGalleryWindow.IsClosed)
			{
				_imageGalleryWindow = new ClipboardImageGalleryWindow();
				_imageGalleryWindow.VisibleStateChanged += isVisible =>
				{
					_imageGalleryWindowVisible = isVisible;
					UpdatePreviewWindowTopmost();
				};
			}

			if (_previewWindow?.IsVisible == true)
			{
				_previewWindow.Topmost = false;
			}

			_imageGalleryWindow.ShowGallery(targetWindow);
			_imageGalleryWindowVisible = _imageGalleryWindow.IsVisible;
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ClipboardManager: 画像ギャラリーを開けませんでした。");
			MessageBox.Show("画像ギャラリーを開けませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			UpdatePreviewWindowTopmost();
		}
	}

	private static void UpdatePreviewWindowTopmost()
	{
		if (_previewWindow?.IsVisible == true)
		{
			_previewWindow.Topmost = _historyWindow?.IsVisible != true && _imageGalleryWindow?.IsVisible != true;
		}
	}

	private static void RestoreClipboardFromContent(ClipboardStoredContent content, bool pasteAsPlainText)
	{
		switch (content.Kind)
		{
			case ClipboardHistoryKind.Image:
				SetClipboardImage(content.Bytes, content.PlainText);
				break;

			case ClipboardHistoryKind.Html:
				SetClipboardHtml(Encoding.UTF8.GetString(content.Bytes), pasteAsPlainText, content.PlainText);
				break;

			case ClipboardHistoryKind.Rtf:
				SetClipboardRtf(Encoding.UTF8.GetString(content.Bytes), pasteAsPlainText, content.PlainText);
				break;

			case ClipboardHistoryKind.Video:
				string[] paths = ClipboardVideoFiles.Decode(content.Bytes);
				if (paths.Length == 0 || paths.Any(path => !File.Exists(path)))
				{
					throw new FileNotFoundException("動画の元ファイルが見つかりません。移動・削除されていないか確認してください。");
				}

				var videoData = new DataObject();
				if (pasteAsPlainText)
				{
					videoData.SetText(string.Join(Environment.NewLine, paths));
				}
				else
				{
					var files = new System.Collections.Specialized.StringCollection();
					files.AddRange(paths);
					videoData.SetFileDropList(files);
				}
				SetClipboardWithRetry(videoData, "Video");
				break;

			default:
				SetClipboardText(content.PlainText ?? Encoding.UTF8.GetString(content.Bytes));
				break;
		}
	}

	private static void SetClipboardText(string text)
	{
		text = NormalizeTextForClipboardPaste(text);
		var dataObject = new DataObject();
		dataObject.SetText(text);
		SetClipboardWithRetry(dataObject, "Text");
	}

	private static void SetClipboardImage(byte[] bytes, string? plainText)
	{
		using var stream = new MemoryStream(bytes);
		var bitmap = new BitmapImage();
		bitmap.BeginInit();
		bitmap.CacheOption = BitmapCacheOption.OnLoad;
		bitmap.StreamSource = stream;
		bitmap.EndInit();
		bitmap.Freeze();

		if (!string.IsNullOrEmpty(plainText))
		{
			var dataObject = new DataObject();
			dataObject.SetImage(bitmap);
			dataObject.SetText(NormalizeTextForClipboardPaste(plainText));
			SetClipboardWithRetry(dataObject, "Image");
			return;
		}

		CopyImageToClipboard(bitmap);
	}

	private static void SetClipboardHtml(string html, bool pasteAsPlainText, string? plainText)
	{
		if (pasteAsPlainText)
		{
			SetClipboardText(plainText ?? FallbackConvertHtmlToPlainText(html));
			return;
		}

		var dataObject = new DataObject();
		dataObject.SetData(DataFormats.Html, html);

		string text = NormalizeTextForClipboardPaste(plainText ?? FallbackConvertHtmlToPlainText(html));
		if (!string.IsNullOrEmpty(text))
		{
			dataObject.SetText(text);
		}

		SetClipboardWithRetry(dataObject, "Html");
	}

	private static void SetClipboardRtf(string rtf, bool pasteAsPlainText, string? plainText)
	{
		if (pasteAsPlainText)
		{
			SetClipboardText(plainText ?? FallbackConvertRtfToPlainText(rtf));
			return;
		}

		var dataObject = new DataObject();
		dataObject.SetData(DataFormats.Rtf, rtf);

		string text = NormalizeTextForClipboardPaste(plainText ?? FallbackConvertRtfToPlainText(rtf));
		if (!string.IsNullOrEmpty(text))
		{
			dataObject.SetText(text);
		}

		SetClipboardWithRetry(dataObject, "Rtf");
	}

	private static void SetClipboardWithRetry(DataObject dataObject, string contentType)
	{
		// 自分で書き込んだデータを識別し、変更通知が重複しても履歴には追加しない。
		dataObject.SetData(InternalClipboardFormat, "1", autoConvert: false);
		for (int attempt = 1; attempt <= ClipboardSetRetryCount; attempt++)
		{
			try
			{
				System.Windows.Clipboard.SetDataObject(dataObject, true);
				return;
			}
			catch (Exception ex) when (IsClipboardOpenFailure(ex))
			{
				if (attempt >= ClipboardSetRetryCount)
				{
					throw;
				}

				Logger.Debug($"ClipboardManager: クリップボードへの書き込みを再試行します。Type={contentType} Attempt={attempt}/{ClipboardSetRetryCount} Error={ex.Message}");
				Thread.Sleep(ClipboardSetRetryDelayMilliseconds);
			}
		}
	}

	private static bool IsClipboardOpenFailure(Exception exception)
	{
		return exception is ExternalException externalException &&
			externalException.ErrorCode == ClipboardOpenFailedErrorCode;
	}

	private static string NormalizeTextForClipboardPaste(string text)
	{
		return ClipboardTextNormalizer.NormalizeForPaste(text);
	}

	private static void PasteToTargetWindow(IntPtr targetWindow, bool useConsolePaste)
	{
		if (targetWindow == IntPtr.Zero || !NativeMethods.IsWindow(targetWindow))
		{
			Logger.Warning("ClipboardManager: 貼り付け先ウィンドウを特定できませんでした。");
			return;
		}

		if (!NativeMethods.SetForegroundWindow(targetWindow))
		{
			Logger.Warning($"ClipboardManager: 貼り付け先ウィンドウを前面化できませんでした。TargetWindow={FormatHandle(targetWindow)} Win32Error={Marshal.GetLastWin32Error()}");
		}

		if (!WaitForForegroundWindow(targetWindow))
		{
			Logger.Warning($"ClipboardManager: 貼り付け先ウィンドウの前面化を確認できませんでした。TargetWindow={FormatHandle(targetWindow)} ForegroundWindow={FormatHandle(NativeMethods.GetForegroundWindow())}");
		}

		RestoreTargetFocus(targetWindow);
		SendPasteShortcut(targetWindow, useConsolePaste);
	}

	private static IntPtr GetFocusedWindow(IntPtr targetWindow)
	{
		if (targetWindow == IntPtr.Zero)
		{
			return IntPtr.Zero;
		}

		uint threadId = NativeMethods.GetWindowThreadProcessId(targetWindow, out _);
		var info = new NativeMethods.GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<NativeMethods.GuiThreadInfo>() };
		if (threadId == 0 || !NativeMethods.GetGUIThreadInfo(threadId, ref info))
		{
			return IntPtr.Zero;
		}

		return info.HWndFocus;
	}

	private static void RestoreTargetFocus(IntPtr targetWindow)
	{
		IntPtr focusWindow = _targetFocusWindow;
		if (focusWindow == IntPtr.Zero || focusWindow == targetWindow || !NativeMethods.IsWindow(focusWindow) ||
			NativeMethods.GetAncestor(focusWindow, NativeMethods.GA_ROOT) != targetWindow)
		{
			return;
		}

		// 貼り付け先が前面化の処理（フォーカスの自前復元を含む）を終えるまで待ってから比較する。
		IntPtr currentFocus = IntPtr.Zero;
		long startTicks = Environment.TickCount64;
		do
		{
			currentFocus = GetFocusedWindow(targetWindow);
			if (currentFocus == focusWindow)
			{
				return;
			}
			if (currentFocus != IntPtr.Zero)
			{
				break;
			}

			Thread.Sleep(ForegroundRestorePollIntervalMilliseconds);
		}
		while (Environment.TickCount64 - startTicks < FocusRestoreTimeoutMilliseconds);

		uint currentThreadId = NativeMethods.GetCurrentThreadId();
		uint targetThreadId = NativeMethods.GetWindowThreadProcessId(targetWindow, out _);
		if (targetThreadId == 0 || targetThreadId == currentThreadId)
		{
			return;
		}

		if (!NativeMethods.AttachThreadInput(currentThreadId, targetThreadId, true))
		{
			Logger.Warning($"ClipboardManager: 貼り付け先スレッドへの入力接続に失敗しました。TargetWindow={FormatHandle(targetWindow)} Win32Error={Marshal.GetLastWin32Error()}");
			return;
		}

		try
		{
			NativeMethods.SetFocus(focusWindow);
		}
		finally
		{
			NativeMethods.AttachThreadInput(currentThreadId, targetThreadId, false);
		}

		Logger.Debug($"ClipboardManager: 貼り付け先のフォーカスを復元しました。TargetWindow={FormatHandle(targetWindow)} Focus={FormatHandle(currentFocus)} -> {FormatHandle(focusWindow)} Result={FormatHandle(GetFocusedWindow(targetWindow))}");
	}

	private static void SendPasteShortcut(IntPtr targetWindow, bool useConsolePaste)
	{
		if (useConsolePaste)
		{
			Logger.Debug($"ClipboardManager: Console向け貼り付けショートカットを送信します。TargetWindow={FormatHandle(targetWindow)}");
			SendKeyCombination(NativeMethods.VK_SHIFT, NativeMethods.VK_INSERT);
			return;
		}

		SendKeyCombination(NativeMethods.VK_CONTROL, NativeMethods.VK_V);
	}

	private static bool IsConsoleLikeWindow(IntPtr window)
	{
		string className = GetWindowClassName(window);
		if (string.Equals(className, ConsoleWindowClassName, StringComparison.Ordinal) ||
			string.Equals(className, WindowsTerminalClassName, StringComparison.Ordinal))
		{
			return true;
		}

		return IsConsoleLikeProcess(window);
	}

	private static string GetWindowClassName(IntPtr window)
	{
		var className = new StringBuilder(WindowClassNameCapacity);
		int length = NativeMethods.GetClassName(window, className, className.Capacity);
		if (length <= 0)
		{
			return string.Empty;
		}

		return className.ToString();
	}

	private static bool IsConsoleLikeProcess(IntPtr window)
	{
		uint threadProcessId = NativeMethods.GetWindowThreadProcessId(window, out uint processId);
		if (threadProcessId == 0 || processId == 0)
		{
			return false;
		}

		try
		{
			using Process process = Process.GetProcessById(unchecked((int)processId));
			string processName = process.ProcessName;
			return string.Equals(processName, "conhost", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(processName, "OpenConsole", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(processName, "WindowsTerminal", StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
		{
			Logger.Debug($"ClipboardManager: 貼り付け先プロセス名を取得できませんでした。TargetWindow={FormatHandle(window)} ProcessId={processId} Error={ex.Message}");
			return false;
		}
	}

	private static bool WaitForForegroundWindow(IntPtr targetWindow)
	{
		long startTicks = Environment.TickCount64;
		do
		{
			if (NativeMethods.GetForegroundWindow() == targetWindow)
			{
				return true;
			}

			Thread.Sleep(ForegroundRestorePollIntervalMilliseconds);
		}
		while (Environment.TickCount64 - startTicks < ForegroundRestoreTimeoutMilliseconds);

		return NativeMethods.GetForegroundWindow() == targetWindow;
	}

	private static string FallbackConvertHtmlToPlainText(string html)
	{
		return ClipboardHtmlTextConverter.FallbackConvertToPlainText(html);
	}

	private static string FallbackConvertRtfToPlainText(string rtf)
	{
		try
		{
			var richTextBox = new System.Windows.Controls.RichTextBox();
			var range = new TextRange(richTextBox.Document.ContentStart, richTextBox.Document.ContentEnd);
			using var stream = new MemoryStream(Encoding.UTF8.GetBytes(rtf));
			range.Load(stream, DataFormats.Rtf);
			return range.Text;
		}
		catch
		{
			return string.Empty;
		}
	}

	private static bool IsWindowsKey(int vkCode)
	{
		return vkCode == NativeMethods.VK_LWIN || vkCode == NativeMethods.VK_RWIN;
	}

	private static bool TryHandleVisibleWindowKey(int vkCode, bool isKeyDown, bool isKeyUp, bool isTemporarilyDisabled)
	{
		if (isKeyUp && vkCode == _historyConsumedKeyUpCode)
		{
			_historyConsumedKeyUpCode = 0;
			return true;
		}

		// 無効中は、ウィンドウを閉じる前に押されたキーの後始末以外は横取りしない。
		if (isTemporarilyDisabled)
		{
			return false;
		}

		// 一度閉じるために使ったEscは、キーを離すまで背後のウィンドウへ渡さない。
		if (isKeyDown && vkCode == NativeMethods.VK_ESCAPE && vkCode == _historyConsumedKeyUpCode)
		{
			return true;
		}

		if (!isKeyDown || IsModifierKeyDown())
		{
			return false;
		}

		if (_isStacking && vkCode == NativeMethods.VK_ESCAPE)
		{
			_historyConsumedKeyUpCode = vkCode;
			DispatchToUi(EndStacking);
			return true;
		}

		if (_historyWindowVisible)
		{
			if (vkCode == NativeMethods.VK_ESCAPE)
			{
				_historyConsumedKeyUpCode = vkCode;
				DispatchToUi(() => _historyWindow?.HideFromKeyboard());
				return true;
			}

			if (_historyWindow?.IsForegroundWindow() == true)
			{
				return false;
			}

			if (IsHistoryNavigationKey(vkCode))
			{
				_historyConsumedKeyUpCode = vkCode;
				int offset = vkCode == NativeMethods.VK_DOWN ? 1 : -1;
				DispatchToUi(() => _historyWindow?.MoveSelectionFromKeyboard(offset));
				return true;
			}

			if (vkCode == NativeMethods.VK_RETURN)
			{
				_historyConsumedKeyUpCode = vkCode;
				DispatchToUi(() => _historyWindow?.ActivateSelectedItemFromKeyboard());
				return true;
			}
		}

		if (_imageGalleryWindowVisible)
		{
			if (vkCode == NativeMethods.VK_ESCAPE)
			{
				_historyConsumedKeyUpCode = vkCode;
				DispatchToUi(() => _imageGalleryWindow?.HideFromKeyboard());
				return true;
			}
		}

		return false;
	}

	private static bool IsWindowsComboKey(int vkCode, bool isTemporarilyDisabled)
	{
		if (vkCode == NativeMethods.VK_D)
		{
			return true;
		}

		// 無効中に受け付けるのは、再び有効にするWin+Dだけにする。
		return !isTemporarilyDisabled &&
			(vkCode == NativeMethods.VK_V || vkCode == NativeMethods.VK_C ||
			vkCode == NativeMethods.VK_B || vkCode == NativeMethods.VK_F);
	}

	private static bool IsHistoryNavigationKey(int vkCode)
	{
		return vkCode == NativeMethods.VK_UP || vkCode == NativeMethods.VK_DOWN;
	}

	private static bool IsModifierKeyDown()
	{
		return IsKeyDown(NativeMethods.VK_CONTROL) ||
			IsKeyDown(NativeMethods.VK_SHIFT) ||
			IsKeyDown(NativeMethods.VK_MENU) ||
			IsPhysicalWindowsKeyDown();
	}

	private static bool IsPhysicalWindowsKeyDown()
	{
		return IsKeyDown(NativeMethods.VK_LWIN) || IsKeyDown(NativeMethods.VK_RWIN);
	}

	private static bool IsKeyDown(int vkCode)
	{
		return (NativeMethods.GetAsyncKeyState(vkCode) & unchecked((short)0x8000)) != 0;
	}

	private static void NeutralizeWindowsKey()
	{
		SendKeyPress(NativeMethods.VK_CONTROL);
	}

	private static void ReplaySuppressedWindowsKeyDown()
	{
		if (!_winKeySuppressed)
		{
			return;
		}

		int vkCode = _suppressedWinKeyCode == 0 ? NativeMethods.VK_LWIN : _suppressedWinKeyCode;
		_winKeySuppressed = false;
		_winComboHandled = false;
		SendKeyDown(vkCode);
	}

	private static void ResetSuppressedWindowsKeyState()
	{
		_winKeySuppressed = false;
		_winComboHandled = false;
		_suppressedWinKeyCode = 0;
	}

	private static void SendKeyPress(int vkCode)
	{
		var inputs = new[]
		{
			CreateKeyInput(vkCode, false),
			CreateKeyInput(vkCode, true)
		};

		SendInput(inputs, "key press");
	}

	private static void SendKeyDown(int vkCode)
	{
		var inputs = new[]
		{
			CreateKeyInput(vkCode, false)
		};

		SendInput(inputs, "key down");
	}

	private static void SendKeyCombination(int modifierVkCode, int keyVkCode)
	{
		var inputs = new[]
		{
			CreateKeyInput(modifierVkCode, false),
			CreateKeyInput(keyVkCode, false),
			CreateKeyInput(keyVkCode, true),
			CreateKeyInput(modifierVkCode, true)
		};

		SendInput(inputs, "key combination");
	}

	private static void SendInput(NativeMethods.Input[] inputs, string operation)
	{
		int inputSize = Marshal.SizeOf<NativeMethods.Input>();
		uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, inputSize);
		if (sent != inputs.Length)
		{
			int win32Error = Marshal.GetLastWin32Error();
			Logger.Warning($"ClipboardManager: SendInput に失敗しました。Operation={operation} Sent={sent}/{inputs.Length} InputSize={inputSize} Win32Error={win32Error}");
		}
	}

	private static NativeMethods.Input CreateKeyInput(int vkCode, bool keyUp)
	{
		return new NativeMethods.Input
		{
			Type = NativeMethods.INPUT_KEYBOARD,
			U = new NativeMethods.InputUnion
			{
				Ki = new NativeMethods.KeyboardInput
				{
					WVk = (ushort)vkCode,
					DwFlags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0
				}
			}
		};
	}

	private sealed class ClipboardMonitorWindow : IDisposable
	{
		private readonly HwndSource _source;
		private bool _registeredWinVHotkey;
		private bool _registeredWinCHotkey;
		private bool _registeredWinBHotkey;
		private bool _registeredWinFHotkey;
		private bool _isDisposed;

		public ClipboardMonitorWindow()
		{
			var parameters = new HwndSourceParameters("Clipboard Monitor")
			{
				Width = 0,
				Height = 0,
				WindowStyle = 0
			};
			_source = new HwndSource(parameters);
			_source.AddHook(WndProc);

			NativeMethods.AddClipboardFormatListener(_source.Handle);
			RegisterHotKeys();
		}

		public void Dispose()
		{
			if (_isDisposed)
			{
				return;
			}

			_isDisposed = true;
			UnregisterHotKeys();
			NativeMethods.RemoveClipboardFormatListener(_source.Handle);
			_source.RemoveHook(WndProc);
			_source.Dispose();
		}

		/// <summary>無効中はWindows標準のショートカットを使えるよう、登録したホットキーを解除する。</summary>
		public void SetHotKeysEnabled(bool enabled)
		{
			if (_isDisposed)
			{
				return;
			}

			if (enabled)
			{
				RegisterHotKeys();
			}
			else
			{
				UnregisterHotKeys();
			}
		}

		private void RegisterHotKeys()
		{
			_registeredWinCHotkey = _registeredWinCHotkey || RegisterHotKey(NativeMethods.HOTKEY_ID_WIN_C, NativeMethods.VK_C, "Win+C");
			_registeredWinVHotkey = _registeredWinVHotkey || RegisterHotKey(NativeMethods.HOTKEY_ID_WIN_V, NativeMethods.VK_V, "Win+V");
			_registeredWinBHotkey = _registeredWinBHotkey || RegisterHotKey(NativeMethods.HOTKEY_ID_WIN_B, NativeMethods.VK_B, "Win+B");
			_registeredWinFHotkey = _registeredWinFHotkey || RegisterHotKey(NativeMethods.HOTKEY_ID_WIN_F, NativeMethods.VK_F, "Win+F");
		}

		private bool RegisterHotKey(int id, int vkCode, string name)
		{
			bool registered = NativeMethods.RegisterHotKey(
				_source.Handle,
				id,
				NativeMethods.MOD_WIN | NativeMethods.MOD_NOREPEAT,
				(uint)vkCode);

			if (registered)
			{
				Logger.Debug($"ClipboardManager: {name} ホットキーを登録しました。");
			}
			else
			{
				Logger.Warning($"ClipboardManager: {name} ホットキー登録に失敗しました。低レベルフックで代替します。Win32Error={Marshal.GetLastWin32Error()}");
			}

			return registered;
		}

		private void UnregisterHotKeys()
		{
			if (_registeredWinCHotkey)
			{
				NativeMethods.UnregisterHotKey(_source.Handle, NativeMethods.HOTKEY_ID_WIN_C);
				_registeredWinCHotkey = false;
			}

			if (_registeredWinVHotkey)
			{
				NativeMethods.UnregisterHotKey(_source.Handle, NativeMethods.HOTKEY_ID_WIN_V);
				_registeredWinVHotkey = false;
			}

			if (_registeredWinBHotkey)
			{
				NativeMethods.UnregisterHotKey(_source.Handle, NativeMethods.HOTKEY_ID_WIN_B);
				_registeredWinBHotkey = false;
			}

			if (_registeredWinFHotkey)
			{
				NativeMethods.UnregisterHotKey(_source.Handle, NativeMethods.HOTKEY_ID_WIN_F);
				_registeredWinFHotkey = false;
			}
		}

		private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
		{
			// 解除前に届いていたホットキーは、無効中なので何もしない。
			if (msg == NativeMethods.WM_HOTKEY && _isTemporarilyDisabled)
			{
				handled = true;
				return IntPtr.Zero;
			}

			if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == NativeMethods.HOTKEY_ID_WIN_C)
			{
				StartStackingFromHotKey();
				handled = true;
				return IntPtr.Zero;
			}

			if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == NativeMethods.HOTKEY_ID_WIN_V)
			{
				HandleWinVFromHotKey();
				handled = true;
				return IntPtr.Zero;
			}

			if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == NativeMethods.HOTKEY_ID_WIN_B)
			{
				ShowImageGalleryFromHotKey();
				handled = true;
				return IntPtr.Zero;
			}

			if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == NativeMethods.HOTKEY_ID_WIN_F)
			{
				ShowClipboardPreviewFromHotKey();
				handled = true;
				return IntPtr.Zero;
			}

			if (msg == NativeMethods.WM_CLIPBOARDUPDATE && !_isTemporarilyDisabled)
			{
				SaveClipboardToDatabase();
			}

			return IntPtr.Zero;
		}
	}
}
