using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace WindowsPerformance {
internal static class WorkerChannel {
    const int ConnectTimeoutMs = 20000;
    const int RequestLimit = 64 * 1024;
    const int ReplyLimit = 1024 * 1024;
    static readonly UTF8Encoding WireEncoding = new UTF8Encoding(false, true);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static string Digest(byte[] payload) {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "");
    }

    internal static NamedPipeServerStream Create(Guid id) {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var identity = WindowsIdentity.GetCurrent())
            acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return new NamedPipeServerStream("WindowsPerformance-" + id.ToString("N"), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl);
    }

    internal static byte[] Encode(object data) {
        return WireEncoding.GetBytes(Util.Json().Serialize(data));
    }

    internal static byte[] ReadFrame(Stream stream, int limit) {
        using (var reader = new BinaryReader(stream, WireEncoding, true)) {
            int length = reader.ReadInt32();
            if (length <= 0 || length > limit) throw new InvalidDataException("Недопустимый размер сообщения исполнителя.");
            byte[] frame = reader.ReadBytes(length);
            if (frame.Length != length) throw new EndOfStreamException("Исполнитель завершился до передачи полного сообщения.");
            return frame;
        }
    }

    static void WriteFrame(Stream stream, byte[] payload, int limit) {
        if (payload.Length == 0 || payload.Length > limit) throw new InvalidDataException("Сообщение исполнителя слишком велико.");
        using (var writer = new BinaryWriter(stream, WireEncoding, true)) {
            writer.Write(payload.Length);
            writer.Write(payload);
        }
    }

    static async Task<byte[]> ReadBytesAsync(Stream stream,int count) {
        var bytes=new byte[count];
        for(int offset=0;offset<count;) {
            int read=await stream.ReadAsync(bytes,offset,count-offset).ConfigureAwait(false);
            if(read==0) throw new EndOfStreamException("Исполнитель закрыл канал.");
            offset+=read;
        }
        return bytes;
    }

    static async Task<byte[]> ReadReplyAsync(Stream pipe) {
        byte[] header=await ReadBytesAsync(pipe,sizeof(int)).ConfigureAwait(false);
        int length=BitConverter.ToInt32(header,0);
        if(length<=0 || length>ReplyLimit) throw new InvalidDataException("Недопустимый размер ответа.");
        return await ReadBytesAsync(pipe,length).ConfigureAwait(false);
    }

    internal static async Task<Result> WaitForReply(Stream pipe,TimeSpan maximumWait) {
        var reply=ReadReplyAsync(pipe);
        using(var timer=new System.Threading.CancellationTokenSource()) {
            var timeout=Task.Delay(maximumWait,timer.Token);
            if(await Task.WhenAny(reply,timeout).ConfigureAwait(false)!=reply) {
                // The caller closes the pipe. Observe the pending read when Windows completes it.
                ObserveFailure(reply);
                throw new TimeoutException("Ожидание ответа завершено. Исполнитель может продолжать работу. Проверьте состояние операции перед повтором.");
            }
            timer.Cancel();
        }
        var result=Util.Json().Deserialize<Result>(WireEncoding.GetString(await reply.ConfigureAwait(false)));
        if(result==null || result.Message==null) throw new InvalidDataException("Исполнитель передал пустой результат.");
        return result;
    }

    static void ObserveFailure(Task task) {
        task.ContinueWith(t=>t.Exception.Handle(_=>true),TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
    }

    internal static Result Exchange(NamedPipeServerStream pipe, int workerPid, byte[] payload) {
        var connection = pipe.BeginWaitForConnection(null, null);
        using (var signal = connection.AsyncWaitHandle) {
            if (!signal.WaitOne(ConnectTimeoutMs)) throw new TimeoutException("Исполнитель не подключился. Проверьте подтверждение запуска Windows.");
            pipe.EndWaitForConnection(connection);
        }
        uint actual;
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out actual)) throw new Win32Exception();
        if (actual != workerPid) throw new UnauthorizedAccessException("Подключился другой процесс. Запрос отменён.");
        WriteFrame(pipe, payload, RequestLimit);
        return WaitForReply(pipe,TimeSpan.FromHours(12)+TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();
    }

    internal static Task<Result> RunAsync(Request request,IProgress<int> started=null) {
        request.UserSid = Util.Sid;
        request.Machine = Util.Machine;
        byte[] payload = Encode(request);
        if (payload.Length > RequestLimit) throw new InvalidDataException("Запрос слишком велик.");
        return Task.Run(() => {
            Guid id = Guid.NewGuid();
            using (var current = Process.GetCurrentProcess())
            using (var server = Create(id)) {
                string args = "--worker " + id.ToString("N") + " " + current.Id.ToString(CultureInfo.InvariantCulture) + " " + Digest(payload);
                var start = new ProcessStartInfo(Application.ExecutablePath, args) {
                    UseShellExecute = true, Verb = Util.Admin ? "" : "runas", WorkingDirectory = Environment.SystemDirectory
                };
                try {
                    using (var child = Process.Start(start)) {
                        if(started!=null) started.Report(child.Id);
                        return Exchange(server, child.Id, payload);
                    }
                } catch (Win32Exception ex) {
                    if (ex.NativeErrorCode == 1223) return new Result { Cancelled = true, Message = "Запуск отменён в окне Windows." };
                    throw;
                }
            }
        });
    }

    internal static int Receive(Guid id, int parentPid, string expectedDigest, Func<Request, Result> execute) {
        using (var pipe = new NamedPipeClientStream(".", "WindowsPerformance-" + id.ToString("N"),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.None, TokenImpersonationLevel.Anonymous,
            HandleInheritability.None)) {
            pipe.Connect(ConnectTimeoutMs);
            uint actual;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out actual)) throw new Win32Exception();
            if (actual != parentPid) throw new UnauthorizedAccessException("Не удалось подтвердить процесс, отправивший запрос.");
            using (var parent = Process.GetProcessById(parentPid))
            using (var self = Process.GetCurrentProcess())
                if (!String.Equals(parent.MainModule.FileName, self.MainModule.FileName, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Запрос поступил из другого приложения.");
            Result result;
            try {
                byte[] payload = ReadFrame(pipe, RequestLimit);
                if (!String.Equals(expectedDigest, Digest(payload), StringComparison.Ordinal))
                    throw new InvalidDataException("Запрос изменился после подтверждения.");
                Request request = Util.Json().Deserialize<Request>(WireEncoding.GetString(payload));
                if (request == null || request.UserSid != Util.Sid || request.Machine != Util.Machine)
                    throw new UnauthorizedAccessException("Для действия требуется та же учётная запись и компьютер.");
                result = execute(request);
            } catch (Exception ex) { result = new Result { Message = ex.Message }; }
            if (result.Message != null && result.Message.Length > 64000)
                result.Message = result.Message.Substring(0, 64000) + Environment.NewLine + "Вывод сокращён.";
            try { WriteFrame(pipe, Encode(result), ReplyLimit); }
            catch(IOException) { /* The user may have closed the window while the operation was running. */ }
            return result.Success ? 0 : 1;
        }
    }

    internal static int ExecuteWorker(Engine engine, string[] args) {
        Guid id;
        int pid;
        if (args.Length != 4 || !Guid.TryParseExact(args[1], "N", out id) ||
            !Int32.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0 ||
            args[3].Length != 64) return 1;
        return Receive(id, pid, args[3], request => {
            if (!Util.Admin) throw new UnauthorizedAccessException("Для действия нужны права администратора.");
            return Util.WithChangeLock(() => {
                switch (request.Action) {
                    case "Apply": return new Result { Success = true, Message = engine.ApplyConfirmed(request.Selected, request.ExperimentalAllowed, request.PreviewDigest) };
                    case "Restore": return new Result { Success = true, Message = engine.RestoreConfirmed(request.Backup,request.PreviewDigest) };
                    case "DiskAnalyze": case "DiskOptimize":
                        return DiskMaintenance.Run(request.Drive, request.VolumeGuid, request.Action == "DiskOptimize", request.NormalPriority);
                    default: throw new InvalidDataException("Неизвестное действие.");
                }
            });
        });
    }
}
}
