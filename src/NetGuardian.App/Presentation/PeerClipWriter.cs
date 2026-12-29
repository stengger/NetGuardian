using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.App.Presentation;

// 调用方在同一桌面线程把尚待取齐的标记和待写片段合计限制为 12 个。
// 写入与回读串行执行，无需等待 UI 处理回执，关窗时可以限时排空。
internal sealed class PeerClipWriter(Action<Clip, int, bool> completed,
    Func<ClipStore, Clip, string>? save = null)
{
    private readonly object _gate = new();
    private readonly Queue<(Clip Clip, int Generation)> _queue = new();
    private Task _worker = Task.CompletedTask;
    private bool _running, _failed;
    internal int Count { get { lock (_gate) return _queue.Count; } }
    internal bool Failed { get { lock (_gate) return _failed; } }

    internal Task Write(ClipStore history, IEnumerable<Clip> clips, int generation, bool retry = true)
    {
        lock (_gate)
        {
            foreach (var item in clips)
                if (item.Frames.Length > 0) _queue.Enqueue((item, generation));
            if (_running || _queue.Count == 0 || _failed && !retry) return _worker;
            _failed = false;
            _running = true;
            return _worker = Task.Run(() => Drain(history));
        }
    }

    private static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or System.Text.Json.JsonException or System.Security.SecurityException or
        ArgumentException or NotSupportedException or InvalidOperationException;

    private void Drain(ClipStore history)
    {
        while (true)
        {
            (Clip Clip, int Generation) next;
            lock (_gate)
            {
                if (!_queue.TryPeek(out next)) { _running = false; return; }
            }
            var (clip, generation) = next;
            string path;
            try { path = save == null ? history.SaveFile(clip) : save(history, clip); }
            catch (Exception e) when (StorageError(e))
            {
                lock (_gate) { _failed = true; _running = false; }
                return;
            }

            // 文件已创建但无法核实时保留未确认状态，避免重试时重复生成同一片段。
            var verified = false;
            try
            {
                var saved = ClipStore.Read(path);
                verified = saved.At == clip.At && saved.Kind == clip.Kind && saved.Interrupted == clip.Interrupted
                    && saved.Trigger == clip.Trigger && saved.Frames.AsSpan().SequenceEqual(clip.Frames);
            }
            catch (Exception e) when (StorageError(e)) { }
            lock (_gate)
            {
                _queue.Dequeue();
                _failed = false;
            }
            completed(clip, generation, verified);
        }
    }
}
