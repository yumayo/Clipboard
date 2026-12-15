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
		// ログイン時起動ではカレントディレクトリがC:\Windows\System32になるため、実行ファイルの場所を基準にする。
		// 実行ファイルの場所へ書き込めない場合は保存先フォルダーを使い、どちらも使えなくても起動は継続する。
		string[] logDirectories =
		{
			Path.Combine(AppContext.BaseDirectory, "log"),
			Path.Combine(ClipboardSettings.ApplicationDirectoryPath, "log")
		};
		foreach (string logDirectory in logDirectories)
		{
			// APPDATAを取得できない環境では相対パスになり、カレントディレクトリを基準にしてしまうため使わない。
			if (!Path.IsPathFullyQualified(logDirectory))
			{
				continue;
			}

			try
			{
				Directory.CreateDirectory(logDirectory);
				var streamWriter = File.AppendText(Path.Join(logDirectory, LogName + ".log"));
				var textWriterSynchronized = TextWriter.Synchronized(streamWriter);

				_singleton?._textWriterSynchronized.Dispose();
				_singleton = new Logger(textWriterSynchronized);
				return;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				// 次の候補へ切り替える。
			}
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
