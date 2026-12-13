using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace FolderPeek.Services
{
    /// <summary>
    /// 专用单线程 STA 队列执行器，隔离高耗时缩略图与轻快基础图标请求
    /// </summary>
    internal sealed class StaWorkQueue<TPayload> : IDisposable
    {
        private sealed class WorkEntry
        {
            public required TPayload Payload { get; init; }
            public CancellationToken Token { get; init; }
            public required TaskCompletionSource<BitmapSource?> Tcs { get; init; }
        }

        private readonly BlockingCollection<WorkEntry> _queue = new();
        private readonly Func<TPayload, BitmapSource?> _executor;
        private readonly Thread _staThread;
        private volatile bool _isRunning = true;

        public StaWorkQueue(string threadName, Func<TPayload, BitmapSource?> executor)
        {
            _executor = executor;
            _staThread = new Thread(ProcessQueue)
            {
                IsBackground = true,
                Name = threadName
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
        }

        public async Task<BitmapSource?> EnqueueAsync(TPayload payload, CancellationToken cancellationToken)
        {
            if (!_isRunning || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var entry = new WorkEntry
            {
                Payload = payload,
                Token = cancellationToken,
                Tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously)
            };

            try
            {
                _queue.Add(entry);
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            try
            {
                var delayTask = Task.Delay(1500, cancellationToken);
                var completed = await Task.WhenAny(entry.Tcs.Task, delayTask).ConfigureAwait(false);
                if (completed == entry.Tcs.Task && entry.Tcs.Task.IsCompletedSuccessfully)
                {
                    return entry.Tcs.Task.Result;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException)
            {
            }

            return null;
        }

        private void ProcessQueue()
        {
            while (_isRunning)
            {
                WorkEntry? entry = null;
                try
                {
                    entry = _queue.Take();
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                if (entry == null) continue;

                if (entry.Token.IsCancellationRequested)
                {
                    entry.Tcs.TrySetResult(null);
                    continue;
                }

                BitmapSource? result = null;
                try
                {
                    result = _executor(entry.Payload);
                }
                catch
                {
                    result = null;
                }

                entry.Tcs.TrySetResult(result);
            }
        }

        public void Dispose()
        {
            _isRunning = false;
            _queue.CompleteAdding();
        }
    }
}
