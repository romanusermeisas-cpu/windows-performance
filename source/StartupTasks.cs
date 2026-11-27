using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml;
using System.Threading;

namespace WindowsPerformance {
static class StartupTasks {
    const string Schema="http://schemas.microsoft.com/windows/2004/02/mit/task";
    internal static StartupEntry Parse(string path,bool enabled,string xml) {
        var doc=new XmlDocument {XmlResolver=null};
        using(var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings {
            DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=1024*1024})) doc.Load(reader);
        var ns=new XmlNamespaceManager(doc.NameTable);ns.AddNamespace("t",Schema);
        var triggers=doc.SelectNodes("/t:Task/t:Triggers/t:LogonTrigger | /t:Task/t:Triggers/t:BootTrigger",ns).Cast<XmlNode>().ToArray();
        if(triggers.Length==0) return null;
        var kinds=triggers.Select(t=>{
            var active=t.SelectSingleNode("t:Enabled",ns);
            string kind=t.LocalName=="LogonTrigger"?"При входе":"При загрузке";
            return kind+(active!=null && !XmlConvert.ToBoolean(active.InnerText.Trim())?" (триггер отключён)":"");
        }).Distinct().ToArray();
        var actions=doc.SelectNodes("/t:Task/t:Actions/*",ns).Cast<XmlNode>().Select(a=>{
            if(a.LocalName!="Exec") return a.LocalName;
            var command=a.SelectSingleNode("t:Command",ns);var args=a.SelectSingleNode("t:Arguments",ns);
            return (command==null?"":command.InnerText)+(args==null?"":" "+args.InnerText);
        });
        return new StartupEntry {Name=Path.GetFileName(path),Scope="Планировщик",Location=path,IsTask=true,
            Target=String.Join(" | ",actions),Status=String.Join(", ",kinds)+(enabled?"":" · задача отключена")};
    }
    static void Release(object o) {if(o!=null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);}
    static bool ReadError(Exception ex) {return CleanupFiles.ItemError(ex) || ex is COMException || ex is XmlException || ex is FormatException;}
    internal static void Read(StartupInventory result,CancellationToken token) {
        dynamic service=null;
        var queue=new Queue<string>();queue.Enqueue(@"\");
        var timer=Stopwatch.StartNew();
        int examined=0;
        try {
            var type=Type.GetTypeFromProgID("Schedule.Service");
            if(type==null) throw new IOException("Служба планировщика недоступна.");
            service=Activator.CreateInstance(type);service.Connect();
            while(queue.Count>0) {
                token.ThrowIfCancellationRequested();
                string path=queue.Dequeue();dynamic folder=null,subfolders=null,tasks=null;
                try {
                    folder=service.GetFolder(path);
                    subfolders=folder.GetFolders(0);
                    int count=subfolders.Count;
                    for(int i=1;i<=count;i++) {
                        dynamic child=null;
                        try {child=subfolders[i];queue.Enqueue((string)child.Path);}
                        finally {Release(child);}
                        if(queue.Count>4096) throw new TimeoutException();
                    }
                    tasks=folder.GetTasks(1);
                    count=tasks.Count;
                    for(int i=1;i<=count;i++) {
                        token.ThrowIfCancellationRequested();
                        if(++examined>4096 || timer.Elapsed.TotalSeconds>15) throw new TimeoutException();
                        dynamic task=null;
                        try {
                            task=tasks[i];
                            StartupEntry entry=Parse((string)task.Path,(bool)task.Enabled,(string)task.Xml);
                            if(entry!=null) result.Rows.Add(entry);
                        } catch(Exception ex) {if(!ReadError(ex)) throw;result.Issues.Add(path+" — "+ex.Message);}
                        finally {Release(task);}
                    }
                } catch(Exception ex) {if(!ReadError(ex)) throw;result.Issues.Add(path+" — "+ex.Message);}
                finally {Release(tasks);Release(subfolders);Release(folder);}
                if(timer.Elapsed.TotalSeconds>15 || queue.Count>4096) throw new TimeoutException();
            }
        } catch(TimeoutException) {result.Issues.Add("Планировщик проверен частично: достигнут предел просмотра.");}
          catch(Exception ex) {if(!ReadError(ex)) throw;result.Issues.Add("Планировщик — "+ex.Message);}
        finally {Release(service);}
    }
}
}
