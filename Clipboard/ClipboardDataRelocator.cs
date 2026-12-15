using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Clipboard;

/// <summary>
/// %APPDATA%\yumayo直下に保存していたデータを%APPDATA%\yumayo\Clipboard以下へまとめる。
/// </summary>
internal static class ClipboardDataRelocator
{
	private const string LegacyFilesRelocatedFlag = "legacy_files_relocated_to_legacy_directory";
	private const string LegacySettingsFileName = "settings.json";
	private static readonly string[] DatabaseSidecarSuffixes = { "-journal", "-wal", "-shm" };

	/// <summary>
	/// DBと画像を新しい保存先へ移動する。DBを開く前に呼び出す。
	/// 移動できない場合に新しい空のDBを作らないよう、失敗時は例外を投げる。
	/// </summary>
	public static void RelocateDatabaseAndImages()
	{
		Directory.CreateDirectory(ClipboardSettings.ApplicationDirectoryPath);
		if (RelocateDatabase())
		{
			RelocateImageObjects();
		}
	}

	/// <summary>
	/// 保存先フォルダーに残っている旧バージョンの履歴ファイルとsettings.jsonをlegacyフォルダーへ移動する。
	/// 旧バージョンの保存先%APPDATA%\yumayo\clipboardは、大文字・小文字を区別しないWindowsでは新しい保存先と同じフォルダーになる。
	/// 後から利用者が置いたファイルを動かさないよう、すべて移動できたら二度と実行しない。
	/// </summary>
	/// <returns>旧ファイルをすべてlegacyフォルダーへ移動できた場合はtrue。</returns>
	public static bool RelocateLegacyFilesIfNeeded()
	{
		try
		{
			if (ClipboardDatabase.GetMigrationFlag(LegacyFilesRelocatedFlag))
			{
				return true;
			}

			string legacyDirectory = ClipboardSettings.LegacyBaseDirectoryPath;
			var keptDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
			{
				Path.GetFileName(ClipboardSettings.ImageObjectDirectoryPath),
				Path.GetFileName(ClipboardSettings.LogDirectoryPath),
				Path.GetFileName(legacyDirectory)
			};

			var baseDirectory = new DirectoryInfo(ClipboardSettings.ApplicationDirectoryPath);
			bool succeeded = true;
			foreach (DirectoryInfo directory in baseDirectory.EnumerateDirectories().ToList())
			{
				if (keptDirectoryNames.Contains(directory.Name) || !IsLegacyDirectory(directory))
				{
					continue;
				}

				succeeded &= TryMoveToLegacy(directory.FullName, isDirectory: true);
			}

			foreach (FileInfo file in baseDirectory.EnumerateFiles().ToList())
			{
				if (!IsLegacyFile(file))
				{
					continue;
				}

				succeeded &= TryMoveToLegacy(file.FullName, isDirectory: false);
			}

			if (!succeeded)
			{
				Logger.Warning("ClipboardDataRelocator: 移動できなかった旧ファイルがあるため、次回起動時に再試行します。");
				return false;
			}

			ClipboardDatabase.SetMigrationFlag(LegacyFilesRelocatedFlag);
			return true;
		}
		catch (Exception ex)
		{
			// 旧ファイルの整理に失敗しても、履歴の利用には影響しないため起動は継続する。
			Logger.Error(ex, "ClipboardDataRelocator: 旧ファイルをlegacyフォルダーへ移動できませんでした。");
			return false;
		}
	}

	/// <returns>旧DBを残さずに済んだ場合はtrue。旧DBを残す場合は、旧DBが参照する画像も動かさない。</returns>
	private static bool RelocateDatabase()
	{
		string source = ClipboardSettings.PreviousDatabaseFilePath;
		string destination = ClipboardSettings.DatabaseFilePath;
		if (!File.Exists(source))
		{
			return true;
		}

		if (File.Exists(destination))
		{
			// どちらが正しい履歴か判断できないため、新しい保存先を使い、旧DBと旧画像には手を付けない。
			Logger.Warning($"ClipboardDataRelocator: 新しい保存先にDBがあるため、旧DBと旧画像は移動せずに残します。Source={source}");
			return false;
		}

		// 旧バージョンが常駐したままDBを移動すると、旧バージョンが元の場所へ空のDBを作り、その間の履歴を保存できなくなる。
		if (IsAnotherInstanceRunning())
		{
			throw new IOException("別のClipboardが起動しているため、DBを移動できません。");
		}

		// 書きかけのジャーナルが残っている場合も整合性を保てるよう、本体より先に移動する。
		var movedSidecars = new List<(string Source, string Destination)>();
		try
		{
			foreach (string suffix in DatabaseSidecarSuffixes)
			{
				string sidecarDestination = destination + suffix;
				string sidecarSource = source + suffix;
				if (!File.Exists(sidecarSource))
				{
					// 移動先にだけある場合は、前回の移動が本体の移動前に中断したものとして、そのまま本体と組み合わせる。
					// 本体を移動できなかった場合に旧DBと揃うよう、元へ戻す対象にも含める。
					if (File.Exists(sidecarDestination))
					{
						movedSidecars.Add((sidecarSource, sidecarDestination));
					}
					continue;
				}

				if (File.Exists(sidecarDestination))
				{
					// 移動元にもある場合は、移動先のものを旧DBと対応しない古いジャーナルとして退避する。
					File.Move(sidecarDestination, GetUniquePath(sidecarDestination + ".old"));
				}

				File.Move(sidecarSource, sidecarDestination);
				movedSidecars.Add((sidecarSource, sidecarDestination));
			}

			File.Move(source, destination);
		}
		catch
		{
			// 本体を移動できなかった場合は、ジャーナルを元の場所へ戻して旧DBを使える状態にする。
			foreach (var (sidecarSource, sidecarDestination) in movedSidecars)
			{
				try
				{
					File.Move(sidecarDestination, sidecarSource);
				}
				catch (Exception ex)
				{
					Logger.Error(ex, $"ClipboardDataRelocator: DBのジャーナルを元の場所へ戻せませんでした。Path={sidecarDestination}");
				}
			}
			throw;
		}

		Logger.Debug($"ClipboardDataRelocator: DBを移動しました。Destination={destination}");
		return true;
	}

	private static bool IsAnotherInstanceRunning()
	{
		using Process current = Process.GetCurrentProcess();
		Process[] processes = Process.GetProcessesByName(current.ProcessName);
		try
		{
			return processes.Any(process => process.Id != current.Id);
		}
		finally
		{
			foreach (Process process in processes)
			{
				process.Dispose();
			}
		}
	}

	private static void RelocateImageObjects()
	{
		string source = ClipboardSettings.PreviousImageObjectDirectoryPath;
		string destination = ClipboardSettings.ImageObjectDirectoryPath;
		if (!Directory.Exists(source))
		{
			return;
		}

		if (!Directory.Exists(destination))
		{
			Directory.Move(source, destination);
			Logger.Debug($"ClipboardDataRelocator: 画像フォルダーを移動しました。Destination={destination}");
			return;
		}

		// 移動先が既にある場合はファイル単位でまとめる。
		// 画像は内容のSHA-256をファイル名にしているため、移動先の内容がファイル名と一致する場合だけ旧側を削除する。
		foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
		{
			string target = Path.Combine(destination, Path.GetRelativePath(source, file));
			if (File.Exists(target) && IsIntactImageObject(target))
			{
				File.SetAttributes(file, FileAttributes.Normal);
				File.Delete(file);
				continue;
			}

			// 移動先がない、または書き込み途中で壊れている場合は旧側で置き換える。
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			if (File.Exists(target))
			{
				File.SetAttributes(target, FileAttributes.Normal);
			}
			File.Move(file, target, overwrite: true);
		}

		DeleteEmptyDirectories(source);
		Logger.Debug($"ClipboardDataRelocator: 画像フォルダーを統合しました。Destination={destination}");
	}

	private static bool IsIntactImageObject(string path)
	{
		string expectedOid = Path.GetFileNameWithoutExtension(path);
		string actualOid = ClipboardContentHash.CalculateSha256(File.ReadAllBytes(path));
		return string.Equals(expectedOid, actualOid, StringComparison.OrdinalIgnoreCase);
	}

	private static void DeleteEmptyDirectories(string directory)
	{
		foreach (string child in Directory.EnumerateDirectories(directory).ToList())
		{
			DeleteEmptyDirectories(child);
		}

		if (!Directory.EnumerateFileSystemEntries(directory).Any())
		{
			Directory.Delete(directory);
		}
	}

	private static bool IsLegacyFile(FileInfo file)
	{
		return string.Equals(file.Name, LegacySettingsFileName, StringComparison.OrdinalIgnoreCase) ||
			IsLegacyHistoryFile(file);
	}

	private static bool IsLegacyHistoryFile(FileInfo file)
	{
		return ClipboardHistoryMetadata.GetKindFromExtension(file.Extension) != ClipboardHistoryKind.Unknown;
	}

	// 旧バージョンの日付フォルダー（yyyyMMdd）と、旧バージョンの形式の履歴ファイルを含むフォルダーだけを移動する。
	private static bool IsLegacyDirectory(DirectoryInfo directory)
	{
		// ジャンクションやシンボリックリンクは旧バージョンが作るものではないため、リンク先を辿らず対象外にする。
		if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
		{
			return false;
		}

		if (DateTime.TryParseExact(directory.Name, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
		{
			return true;
		}

		var options = new EnumerationOptions
		{
			RecurseSubdirectories = true,
			IgnoreInaccessible = true,
			AttributesToSkip = FileAttributes.ReparsePoint
		};
		return directory.EnumerateFiles("*", options).Any(IsLegacyHistoryFile);
	}

	private static bool TryMoveToLegacy(string source, bool isDirectory)
	{
		try
		{
			Directory.CreateDirectory(ClipboardSettings.LegacyBaseDirectoryPath);
			// 同じ名前が既にある場合は連番を付け、既存のファイルを上書きしない。
			string destination = GetUniquePath(Path.Combine(ClipboardSettings.LegacyBaseDirectoryPath, Path.GetFileName(source)));
			if (isDirectory)
			{
				Directory.Move(source, destination);
			}
			else
			{
				File.Move(source, destination);
			}
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Logger.Error(ex, $"ClipboardDataRelocator: 旧ファイルをlegacyフォルダーへ移動できませんでした。Source={source}");
			return false;
		}
	}

	private static string GetUniquePath(string path)
	{
		if (!File.Exists(path) && !Directory.Exists(path))
		{
			return path;
		}

		string directory = Path.GetDirectoryName(path)!;
		string name = Path.GetFileNameWithoutExtension(path);
		string extension = Path.GetExtension(path);
		for (int index = 2; ; index++)
		{
			string candidate = Path.Combine(directory, $"{name} ({index}){extension}");
			if (!File.Exists(candidate) && !Directory.Exists(candidate))
			{
				return candidate;
			}
		}
	}
}
