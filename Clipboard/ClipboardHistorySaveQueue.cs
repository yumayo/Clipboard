using System.Collections.Concurrent;

namespace Clipboard;

/// <summary>
/// クリップボード履歴の保存を、UIスレッドとは別の専用スレッドで順番に実行する。
/// 画像のハッシュ計算・サムネイル生成・DB書き込みや、検索中のDBロック待ちでUIが固まらないようにする。
/// </summary>
internal sealed class ClipboardHistorySaveQueue
{
	// 保存が追いつかない場合でもメモリを使い続けないよう、待機できる件数とデータ量に上限を設ける。
	private const int MaxPendingCount = 64;
	private const long MaxPendingBytes = 256L * 1024 * 1024;
	// 内容のない処理（重複判定のリセットなど）は、保存との順序を保つため空きを待ってから追加する。
	private static readonly TimeSpan ControlEnqueueTimeout = TimeSpan.FromSeconds(1);

	private readonly BlockingCollection<(Action Action, long ByteCount)> _queue = new(MaxPendingCount);
	private readonly Thread _thread;
	private long _pendingBytes;

	public ClipboardHistorySaveQueue()
	{
		_thread = new Thread(Run)
		{
			IsBackground = true,
			Name = "Clipboard History Save"
		};
		// 画像のデコード・エンコードにWPFのイメージングを使うためSTAで動かす。
		_thread.SetApartmentState(ApartmentState.STA);
		_thread.Start();
	}

	/// <summary>保存処理を追加する。待機中のデータ量や件数が上限を超える場合は追加しない。</summary>
	public bool TryEnqueue(Action action, long byteCount)
	{
		// 上限を超える大きな内容でも、待機中の保存がなければ受け付ける。
		long pendingBytes = Interlocked.Add(ref _pendingBytes, byteCount);
		if (pendingBytes > MaxPendingBytes && pendingBytes != byteCount)
		{
			Interlocked.Add(ref _pendingBytes, -byteCount);
			return false;
		}

		if (TryAdd(action, byteCount, TimeSpan.Zero))
		{
			return true;
		}

		Interlocked.Add(ref _pendingBytes, -byteCount);
		return false;
	}

	/// <summary>保存済みの処理より後に実行したい、データを持たない処理を追加する。</summary>
	public bool TryEnqueueControl(Action action)
	{
		return TryAdd(action, 0, ControlEnqueueTimeout);
	}

	public void Stop(TimeSpan timeout)
	{
		_queue.CompleteAdding();
		if (!_thread.Join(timeout))
		{
			Logger.Warning("ClipboardHistorySaveQueue: 履歴の保存が時間内に終わりませんでした。未保存の履歴は破棄します。");
		}
	}

	private bool TryAdd(Action action, long byteCount, TimeSpan timeout)
	{
		try
		{
			return _queue.TryAdd((action, byteCount), timeout);
		}
		catch (InvalidOperationException)
		{
			// 終了処理で追加を締め切った後は受け付けない。
			return false;
		}
	}

	private void Run()
	{
		foreach (var (action, byteCount) in _queue.GetConsumingEnumerable())
		{
			try
			{
				action();
			}
			catch (Exception ex)
			{
				Logger.Error(ex, "ClipboardHistorySaveQueue: 履歴の保存中にエラーが発生しました。");
			}
			finally
			{
				Interlocked.Add(ref _pendingBytes, -byteCount);
			}
		}
	}
}
