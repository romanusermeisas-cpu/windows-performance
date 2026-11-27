using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace WindowsPerformance {
public static partial class Tests {
    static void TestWorkerChannel() {
        byte[] payload = WorkerChannel.Encode(new Request { Action = "SelfTestReadOnly", UserSid = Util.Sid, Machine = Util.Machine });
        string digest = WorkerChannel.Digest(payload);
        using (var current = Process.GetCurrentProcess()) {
            foreach (bool intact in new[] { true, false }) {
                Guid id = Guid.NewGuid();
                string approved = intact ? digest : new string('0', 64);
                using (var server = WorkerChannel.Create(id)) {
                    var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                        "--worker " + id.ToString("N") + " " + current.Id + " " + approved) {
                        UseShellExecute = false, CreateNoWindow = true
                    };
                    using (var child = Process.Start(start)) {
                        Result reply = WorkerChannel.Exchange(server, child.Id, payload);
                        Check(child.WaitForExit(5000) && child.ExitCode != 0 && !reply.Success &&
                            (intact ? reply.Message.Contains("администратора") || reply.Message.Contains("Неизвестное действие")
                                    : reply.Message.Contains("изменился")),
                            intact ? "Private worker channel reaches only the allowlisted command dispatcher"
                                   : "Worker rejects a changed request before dispatch");
                    }
                }
            }
        }
        Guid silent=Guid.NewGuid();
        using(var server=WorkerChannel.Create(silent))
        using(var client=new System.IO.Pipes.NamedPipeClientStream(".","WindowsPerformance-"+silent.ToString("N"),System.IO.Pipes.PipeDirection.InOut)) {
            var connection=server.BeginWaitForConnection(null,null);
            client.Connect(5000);
            server.EndWaitForConnection(connection);
            bool expired=false;
            try { WorkerChannel.WaitForReply(server,TimeSpan.FromMilliseconds(50)).GetAwaiter().GetResult(); }
            catch(TimeoutException) { expired=true; }
            Check(expired && client.IsConnected,"A connected silent worker has a bounded reply wait without terminating the worker");
        }
        var sleeper=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -Command \"Start-Sleep -Milliseconds 400\"") {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        using(var child=Process.Start(sleeper)) {
            Result timed=DiskMaintenance.WaitForDiskCommand(child,"test",TimeSpan.Zero);
            Check(!timed.Success && timed.Message.Contains(child.Id.ToString()) && child.WaitForExit(15000) && child.ExitCode==0,
                "A disk-command timeout reports the process ID and lets the child exit normally");
        }
        using (var oversize = new MemoryStream(BitConverter.GetBytes(Int32.MaxValue)))
            Throws(() => WorkerChannel.ReadFrame(oversize, 65536), "Worker rejects oversized frames before allocation");
        using (var incomplete = new MemoryStream(new byte[] { 2, 0, 0, 0, 1 }))
            Throws(() => WorkerChannel.ReadFrame(incomplete, 65536), "Worker rejects a truncated frame");
    }
}
}
