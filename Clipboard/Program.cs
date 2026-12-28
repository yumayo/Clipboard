using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace Clipboard;

internal static class Program
{
	private static TrayNotifyIcon? _notifyIcon;
	private static bool _isShowingUnhandledExceptionMessage;
	private static bool _isReleasingImageMemory;
	private static long _lastRepeatedExceptionTimestamp;
	private static readonly TimeSpan RepeatedExceptionInterval = TimeSpan.FromSeconds(5);

	[STAThread]
	private static void Main()
	{
		Logger.Setup();
		WinForms.Application.EnableVisualStyles();

		var application = new Application
		{
			ShutdownMode = ShutdownMode.OnExplicitShutdown
		};
		RegisterUnhandledExceptionLogging(application);

		try
		{
			AppTheme.Initialize(application);
			try
			{
				ClipboardDataRelocator.RelocateDatabaseAndImages();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 移動できないまま起動すると新しい保存先に空のDBを作ってしまうため、起動を中止する。
				Logger.Error(ex, "Program: 履歴の保存先を移動できませんでした。");
				MessageBox.Show(
					$"履歴の保存先を{ClipboardSettings.ApplicationDirectoryPath}へ移動できませんでした。\nClipboardが複数起動していないか確認してください。",
					"Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			ClipboardDatabase.Initialize();
			// 旧ファイルの一部だけを移行して移行済みにしないよう、すべてlegacyへ移動できた場合だけ移行する。
			if (!ClipboardDataRelocator.RelocateLegacyFilesIfNeeded())
			{
				Logger.Warning("Program: 旧ファイルをlegacyへ移動できなかったため、旧データの移行は次回起動時に行います。");
			}
			else if (!MigrationProgressWindow.RunIfNeeded())
			{
				Logger.Warning("Program: 旧データの移行が完了しないまま起動を継続します。");
			}

			ClipboardSettings.Load();

			_notifyIcon = new TrayNotifyIcon();
			_notifyIcon.HistoryRequested += (_, _) => ClipboardManager.ShowHistoryWindow();
			_notifyIcon.OpenSaveDirectoryRequested += (_, _) => OpenSaveDirectory();
			_notifyIcon.SettingsRequested += (_, _) => OpenSettings();
			_notifyIcon.HelpRequested += (_, _) => OpenHelp();
			_notifyIcon.ExitRequested += (_, _) => application.Shutdown();

			Logger.Debug("Clipboardを起動しました。");
			ClipboardManager.Start();
			application.Run();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "Program: アプリケーションで致命的な例外が発生しました。");
			MessageBox.Show("アプリケーションでエラーが発生しました。ログを確認してください。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			ClipboardManager.Stop();
			_notifyIcon?.Dispose();
			_notifyIcon = null;
			Logger.Debug("Clipboardを終了しました。");
			Logger.Close();
		}
	}

	private static void RegisterUnhandledExceptionLogging(Application application)
	{
		application.DispatcherUnhandledException += (_, e) =>
		{
			e.Handled = true;
			// メッセージの表示中も描画は続くため、例外が繰り返されてもメッセージを重ねず、ログと解放も間引く。
			if (_isShowingUnhandledExceptionMessage)
			{
				if (_lastRepeatedExceptionTimestamp != 0 &&
					Stopwatch.GetElapsedTime(_lastRepeatedExceptionTimestamp) < RepeatedExceptionInterval)
				{
					return;
				}

				_lastRepeatedExceptionTimestamp = Stopwatch.GetTimestamp();
			}

			Logger.Error(e.Exception, "Program: UIスレッドで未処理例外が発生しました。");
			if (e.Exception is OutOfMemoryException)
			{
				ReleaseImageMemory();
			}

			if (_isShowingUnhandledExceptionMessage)
			{
				return;
			}

			_isShowingUnhandledExceptionMessage = true;
			try
			{
				MessageBox.Show("処理中にエラーが発生しました。ログを確認してください。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
			}
			finally
			{
				_isShowingUnhandledExceptionMessage = false;
			}
		};

		AppDomain.CurrentDomain.UnhandledException += (_, e) =>
		{
			if (e.ExceptionObject is Exception ex)
			{
				Logger.Error(ex, $"Program: 未処理例外が発生しました。IsTerminating={e.IsTerminating}");
			}
			else
			{
				Logger.Error(null, $"Program: 未処理例外が発生しました。IsTerminating={e.IsTerminating} ExceptionObject={e.ExceptionObject}");
			}
		};

		TaskScheduler.UnobservedTaskException += (_, e) =>
		{
			Logger.Error(e.Exception, "Program: タスクで未監視の例外が発生しました。");
			e.SetObserved();
		};
	}

	private static void ReleaseImageMemory()
	{
		if (_isReleasingImageMemory)
		{
			return;
		}

		_isReleasingImageMemory = true;
		try
		{
			ClipboardManager.ReleaseImageMemory();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "Program: メモリ不足時の画像の解放に失敗しました。");
		}
		finally
		{
			_isReleasingImageMemory = false;
		}
	}

	private static void OpenSettings()
	{
		try
		{
			var settingsWindow = new SettingsWindow();
			settingsWindow.ShowDialog();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "設定画面を開けませんでした。");
			MessageBox.Show("設定画面を開けませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private static void OpenHelp()
	{
		try
		{
			var helpWindow = new HelpWindow();
			helpWindow.Show();
			helpWindow.Activate();
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "ヘルプ画面を開けませんでした。");
			MessageBox.Show("ヘルプ画面を開けませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private static void OpenSaveDirectory()
	{
		try
		{
			string directoryPath = ClipboardManager.GetSaveDirectoryPath();
			Directory.CreateDirectory(directoryPath);

			Process.Start(new ProcessStartInfo
			{
				FileName = "explorer.exe",
				Arguments = $"\"{directoryPath}\"",
				UseShellExecute = true
			});
		}
		catch (Exception ex)
		{
			Logger.Error(ex, "保存先フォルダを開けませんでした。");
			MessageBox.Show("保存先フォルダを開けませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}
}

internal sealed class TrayNotifyIcon : IDisposable
{
	private readonly WinForms.NotifyIcon _notifyIcon;
	private readonly WinForms.ContextMenuStrip _contextMenu;
	private readonly Icon _icon;
	private const string NormalText = "クリップボード";
	private const string DisabledText = "クリップボード（一時的に無効）";
	private bool _isDisposed;

	public event EventHandler? HistoryRequested;
	public event EventHandler? OpenSaveDirectoryRequested;
	public event EventHandler? SettingsRequested;
	public event EventHandler? HelpRequested;
	public event EventHandler? ExitRequested;

	public TrayNotifyIcon()
	{
		_icon = LoadIcon();
		_contextMenu = CreateContextMenu();
		AppTheme.ApplyContextMenu(_contextMenu);
		AppTheme.ThemeChanged += AppTheme_ThemeChanged;
		_notifyIcon = new WinForms.NotifyIcon
		{
			Text = ClipboardManager.IsTemporarilyDisabled ? DisabledText : NormalText,
			Icon = _icon,
			ContextMenuStrip = _contextMenu,
			Visible = true
		};
		ClipboardManager.TemporarilyDisabledChanged += ClipboardManager_TemporarilyDisabledChanged;
	}

	public void Dispose()
	{
		if (_isDisposed)
		{
			return;
		}

		_isDisposed = true;
		AppTheme.ThemeChanged -= AppTheme_ThemeChanged;
		ClipboardManager.TemporarilyDisabledChanged -= ClipboardManager_TemporarilyDisabledChanged;
		_notifyIcon.Visible = false;
		_notifyIcon.ContextMenuStrip = null;
		_contextMenu.Close();
		_contextMenu.Dispose();
		_notifyIcon.Dispose();
		_icon.Dispose();
	}

	private void AppTheme_ThemeChanged(object? sender, EventArgs e)
	{
		AppTheme.ApplyContextMenu(_contextMenu);
	}

	private void ClipboardManager_TemporarilyDisabledChanged(object? sender, bool disabled)
	{
		if (_isDisposed)
		{
			return;
		}

		// Win+Dの切り替えは画面に変化がないため、タスクトレイの表示と通知で状態を伝える。
		_notifyIcon.Text = disabled ? DisabledText : NormalText;
		_notifyIcon.ShowBalloonTip(
			2000,
			"Clipboard",
			disabled
				? "一時的に無効にしました。Win + Dで再び有効にできます。"
				: "有効にしました。",
			WinForms.ToolTipIcon.Info);
	}

	private WinForms.ContextMenuStrip CreateContextMenu()
	{
		var menu = new WinForms.ContextMenuStrip();

		menu.Items.Add("履歴を開く", null, (_, _) => InvokeMenuAction("履歴を開く", HistoryRequested));
		menu.Items.Add("保存先を開く", null, (_, _) => InvokeMenuAction("保存先を開く", OpenSaveDirectoryRequested));
		menu.Items.Add("設定", null, (_, _) => InvokeMenuAction("設定", SettingsRequested));

		var disableItem = new WinForms.ToolStripMenuItem("一時的に無効にする (Win + D)");
		disableItem.Click += (_, _) => ClipboardManager.SetTemporarilyDisabled(!ClipboardManager.IsTemporarilyDisabled);
		menu.Items.Add(disableItem);

		var startupItem = new WinForms.ToolStripMenuItem("ログイン時に起動");
		startupItem.Click += (_, _) => ToggleStartupRegistration(startupItem);
		menu.Items.Add(startupItem);
		menu.Opening += (_, _) =>
		{
			startupItem.Checked = StartupRegistration.IsEnabled();
			disableItem.Checked = ClipboardManager.IsTemporarilyDisabled;
		};

		menu.Items.Add("ヘルプ", null, (_, _) => InvokeMenuAction("ヘルプ", HelpRequested));

		menu.Items.Add(new WinForms.ToolStripSeparator());
		menu.Items.Add("終了", null, (_, _) => InvokeMenuAction("終了", ExitRequested));

		return menu;
	}

	private static void ToggleStartupRegistration(WinForms.ToolStripMenuItem item)
	{
		bool enabled = !StartupRegistration.IsEnabled();
		try
		{
			StartupRegistration.SetEnabled(enabled);
			item.Checked = enabled;
		}
		catch (Exception ex)
		{
			Logger.Error(ex, $"Program: ログイン時起動の設定を変更できませんでした。Enabled={enabled}");
			MessageBox.Show("ログイン時に起動の設定を変更できませんでした。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void InvokeMenuAction(string actionName, EventHandler? handler)
	{
		try
		{
			handler?.Invoke(this, EventArgs.Empty);
		}
		catch (Exception ex)
		{
			Logger.Error(ex, $"Program: タスクトレイメニューの処理に失敗しました。Action={actionName}");
			MessageBox.Show($"{actionName} の処理に失敗しました。", "Clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private static Icon LoadIcon()
	{
		string iconPath = ResolveIconPath();
		if (!string.IsNullOrEmpty(iconPath))
		{
			try
			{
				return new Icon(iconPath);
			}
			catch (Exception ex)
			{
				Logger.Error(ex, $"Program: アイコンファイルを読み込めませんでした。Path={iconPath}");
			}
		}

		return (Icon)SystemIcons.Application.Clone();
	}

	private static string ResolveIconPath()
	{
		string baseDirectoryPath = Path.Combine(AppContext.BaseDirectory, "Clipboard.ico");
		if (File.Exists(baseDirectoryPath))
		{
			return baseDirectoryPath;
		}

		string currentDirectoryPath = Path.Combine(Directory.GetCurrentDirectory(), "Clipboard.ico");
		return File.Exists(currentDirectoryPath) ? currentDirectoryPath : string.Empty;
	}
}
