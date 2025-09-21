using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

class Program
{
    static async Task Main(string[] args)
    {
        Console.WriteLine("File copy with suspend/resume/abort (console).");

        string source = args.Length > 0 ? args[0] : Ask("Source file path: ");
        string dest   = args.Length > 1 ? args[1] : Ask("Destination file path: ");
        if (!File.Exists(source))
        {
            Console.WriteLine("Source file doesn't exist.");
            return;
        }

        var pauseEvent = new ManualResetEventSlim(true); // set = running, reset = paused
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        bool abortRequested = false;

        long total = new FileInfo(source).Length;
        long copied = 0;

        var sw = Stopwatch.StartNew();

        // Copy task
        var copyTask = Task.Run(async () =>
        {
            try
            {
                const int bufSize = 64 * 1024;
                byte[] buf = new byte[bufSize];

                using (var fsIn = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufSize, useAsync: true))
                using (var fsOut = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, bufSize, useAsync: true))
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        pauseEvent.Wait(token); // wait here if paused

                        int read = await fsIn.ReadAsync(buf, 0, buf.Length, token);
                        if (read == 0) break;

                        await fsOut.WriteAsync(buf, 0, read, token);
                        Interlocked.Add(ref copied, read);
                    }
                    await fsOut.FlushAsync(token);
                }

                Console.WriteLine();
                Console.WriteLine("Copy finished successfully.");
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine();
                Console.WriteLine("Copy cancelled.");
                // Streams are disposed by using-blocks; delete partial file if requested
                if (abortRequested)
                {
                    try
                    {
                        if (File.Exists(dest)) File.Delete(dest);
                        Console.WriteLine("Partial destination file deleted.");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Could not delete partial file: " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine("Error during copy: " + ex.Message);
            }
        }, token);

        // Progress reporter
        var progressTask = Task.Run(async () =>
        {
            while (!copyTask.IsCompleted)
            {
                PrintProgress(Volatile.Read(ref copied), total, sw.Elapsed);
                await Task.Delay(500);
            }
        });

        // Input loop (separate task)
        var inputTask = Task.Run(() =>
        {
            while (!copyTask.IsCompleted && !token.IsCancellationRequested)
            {
                string? line = Console.ReadLine();
                if (line == null) continue;
                var cmd = line.Trim().ToLowerInvariant();

                switch (cmd)
                {
                    case "suspend":
                    case "pause":
                        if (pauseEvent.IsSet)
                        {
                            pauseEvent.Reset();
                            Console.WriteLine("-> Suspended.");
                        }
                        else Console.WriteLine("-> Already suspended.");
                        break;
                    case "resume":
                    case "continue":
                        if (!pauseEvent.IsSet)
                        {
                            pauseEvent.Set();
                            Console.WriteLine("-> Resumed.");
                        }
                        else Console.WriteLine("-> Already running.");
                        break;
                    case "abort":
                    case "cancel":
                        Console.WriteLine("-> Abort requested...");
                        abortRequested = true;
                        cts.Cancel();
                        pauseEvent.Set(); // wake copy task if it's paused so it can cancel
                        return;
                    case "status":
                        PrintProgress(Volatile.Read(ref copied), total, sw.Elapsed);
                        Console.WriteLine();
                        break;
                    case "help":
                        Console.WriteLine("Commands: suspend | resume | abort | status | help");
                        break;
                    default:
                        Console.WriteLine("Unknown command. Type 'help' for list.");
                        break;
                }
            }
        });

        // Wait
        await copyTask;
        // ensure reporter and input tasks finish
        await Task.WhenAny(progressTask, Task.Delay(200));
        cts.Cancel(); // make sure input task ends
        await Task.WhenAny(inputTask, Task.Delay(200));
    }

    static string Ask(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine()!.Trim('"');
    }

    static void PrintProgress(long done, long total, TimeSpan elapsed)
    {
        double percent = total == 0 ? 100.0 : (done * 100.0 / total);
        double mbDone = done / 1024.0 / 1024.0;
        double mbTotal = total / 1024.0 / 1024.0;
        double speed = elapsed.TotalSeconds > 0 ? mbDone / elapsed.TotalSeconds : 0.0;
        Console.Write($"\r{percent:0.00}% ({mbDone:0.00}/{mbTotal:0.00} MB) - {speed:0.00} MB/s    ");
    }
}
