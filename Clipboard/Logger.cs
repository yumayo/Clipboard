using System.IO;
using System.Text;

namespace Clipboard;

public class Logger
{
	private static Logger? _singleton;

	// 終了処理でログを閉じた後も、別スレッドからの書き込みで例外にならないようにする。
	private static readonly object Sync = new();

	private static readonly string LogName = "Clipboard";

	private readonly TextWriter _textWriterSynchronized;

	private Logger(TextWriter textWriterSynchronized)
	{
		_textWriterSynchronized = textWriterSynchronized;
	}

	public static void Setup()
	{
		// ログイン時起動ではカレントディレクトリがC:\Windows\System32になるため、常に保存先フォルダーを使う。
		string logDirectory = ClipboardSettings.LogDirectoryPath;
		// APPDATAを取得できない環境では相対パスになり、カレントディレクトリを基準にしてしまうため使わない。
		if (!Path.IsPathFullyQualified(logDirectory))
		{
			return;
		}

		try
		{
			Directory.CreateDirectory(logDirectory);
			var streamWriter = File.AppendText(Path.Join(logDirectory, LogName + ".log"));
			var textWriterSynchronized = TextWriter.Synchronized(streamWriter);

			lock (Sync)
			{
				_singleton?._textWriterSynchronized.Dispose();
				_singleton = new Logger(textWriterSynchronized);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
		{
			// ログを書けなくても起動は継続する。
		}
	}

	public static void Debug(object message)
	{
		Write("DEBUG", message);
	}

	public static void Info(object message)
	{
		Write(" INFO", message);
	}

	public static void Warning(object message)
	{
		Write(" WARN", message);
	}

	public static void Error(Exception? exception, object message)
	{
		Write("ERROR", message, exception);
	}

	private static void Write(string type, object message, Exception? exception = null)
	{
		lock (Sync)
		{
			try
			{
				_singleton?.InternalLog(type, message, exception);
			}
			catch (Exception ex) when (ex is IOException or ObjectDisposedException)
			{
				// ログを書けなくても処理は継続する。
			}
		}
	}

	private void InternalLog(string type, object message, Exception? exception = null)
	{
		var now = DateTime.Now;
		var dateTimeString = now.ToString("yyyy-MM-dd HH:mm:ss");
		var sb = new StringBuilder();
		sb.Append(dateTimeString).Append(" ").Append(type).Append(" ").Append(message);
		if (exception != null)
		{
			sb.Append(" Exception: ").Append(exception.Message);
			if (!string.IsNullOrEmpty(exception.StackTrace))
			{
				sb.Append(" StackTrace: ").Append(exception.StackTrace);
			}
		}
		_textWriterSynchronized.Write(sb.ToString());
		_textWriterSynchronized.WriteLine();
		_textWriterSynchronized.Flush();
	}

	public static void Close()
	{
		lock (Sync)
		{
			_singleton?._textWriterSynchronized.Dispose();
			_singleton = null;
		}
	}
}
