using System.IO;
using System.Text;

namespace Clipboard;

public class Logger
{
	private static Logger? _singleton;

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

			_singleton?._textWriterSynchronized.Dispose();
			_singleton = new Logger(textWriterSynchronized);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
		{
			// ログを書けなくても起動は継続する。
		}
	}

	public static void Debug(object message)
	{
		_singleton?.InternalLog("DEBUG", message);
	}

	public static void Info(object message)
	{
		_singleton?.InternalLog(" INFO", message);
	}

	public static void Warning(object message)
	{
		_singleton?.InternalLog(" WARN", message);
	}

	public static void Error(Exception? exception, object message)
	{
		_singleton?.InternalLog("ERROR", message, exception);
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
		_singleton?._textWriterSynchronized.Dispose();
	}
}
