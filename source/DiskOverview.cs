using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace WindowsPerformance {
sealed class DiskCategoryResult {
    internal readonly DiskScope Scope;
    internal readonly DiskPlan Plan;
    internal readonly string Error;
    internal readonly int Count;
    internal readonly long Bytes;
    internal readonly bool Partial;

    internal DiskCategoryResult(DiskScope scope, DiskPlan plan, string error) {
        Scope=scope; Plan=plan; Error=error;
        if(plan==null) { Partial=true; return; }
        var measured=plan.Items.Where(i=>i.Bytes>=0 && i.Action!=DiskAction.Information && i.Action!=DiskAction.EnableHibernate).ToArray();
        Count=measured.Length;
        Bytes=measured.Sum(i=>i.Bytes);
        Partial=plan.Limited || plan.Warnings.Skipped>0 || measured.Any(i=>i.Partial);
    }
    internal string State {
        get {
            if(Error!=null) return "Недоступно · "+Error;
            if(Partial) return "Частично"+(Plan.Limited ? " · достигнут предел" : "")+
                (Plan.Warnings.Skipped>0 ? " · пропущено: "+Plan.Warnings.Skipped : "");
            return Count==0 ? "Ничего не найдено" : "Проверено";
        }
    }
    internal string SizeLabel { get { return Error!=null ? "—" : (Partial ? "≥ " : "")+SpaceUsage.SizeText(Bytes); } }
}

sealed class DiskOverview {
    internal static readonly string[] Titles={"Временные файлы и кэши","Загрузки и установщики","Корзина и файлы Windows",
        "Редко запускаемые игры Steam","Старые папки AppData"};
    internal readonly List<DiskCategoryResult> Categories=new List<DiskCategoryResult>();
    internal readonly string Root;
    internal readonly DateTime Started=DateTime.Now;
    internal readonly long Free, Total;

    internal DiskOverview(string root,long free,long total) { Root=root; Free=free; Total=total; }

    internal static DiskOverview Scan(string drive,CancellationToken token,IProgress<string> progress=null,string expectedVolume=null) {
        token.ThrowIfCancellationRequested();
        var volume=DiskMaintenance.ReadyVolume(drive);
        string volumeGuid=DiskMaintenance.VolumeName(volume.Name);
        if(expectedVolume!=null && !String.Equals(volumeGuid,expectedVolume,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Том был заменён. Обновите список дисков.");
        var snapshot=new DiskOverview(volume.Name,volume.AvailableFreeSpace,volume.TotalSize);
        uint serial=DiskReview.Serial(volume.Name);
        foreach(DiskScope scope in Enum.GetValues(typeof(DiskScope))) {
            token.ThrowIfCancellationRequested();
            if(progress!=null) progress.Report(Titles[(int)scope]);
            try {
                var plan=DiskReview.Scan(drive,scope,token,expectedVolume:volumeGuid);
                if(plan.VolumeId!=serial) throw new InvalidOperationException("Том сменился во время анализа.");
                snapshot.Categories.Add(new DiskCategoryResult(scope,plan,null));
            } catch(Exception ex) {
                if(!CleanupFiles.ItemError(ex)) throw;
                snapshot.Categories.Add(new DiskCategoryResult(scope,null,ex.Message));
            }
            if(DiskReview.Serial(volume.Name)!=serial || !String.Equals(DiskMaintenance.VolumeName(volume.Name),volumeGuid,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Том сменился во время анализа. Повторите поиск.");
        }
        token.ThrowIfCancellationRequested();
        return snapshot;
    }

    internal string TextReport() {
        var report=new StringBuilder();
        report.AppendLine("Обзор тома "+Root+"   ·   "+Started.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine("Свободно "+SpaceUsage.SizeText(Free)+" из "+SpaceUsage.SizeText(Total));
        report.AppendLine("Размеры относятся к найденным объектам. Фактически освобождённое место зависит от выбранных действий.");
        foreach(var row in Categories) {
            report.AppendLine().AppendLine(Titles[(int)row.Scope]+"   ·   "+row.State);
            if(row.Plan==null) continue;
            report.AppendLine("Объектов с измеренным размером: "+row.Count+"   ·   "+row.SizeLabel);
            if(row.Plan.Advisory.Length>0) report.AppendLine(row.Plan.Advisory);
            if(row.Plan.Limited) report.AppendLine("Достигнут предел просмотра.");
            foreach(var warning in row.Plan.Warnings.Issues) report.AppendLine(warning);
            foreach(var item in row.Plan.Items)
                report.AppendLine(item.Title+"   |   "+item.SizeText+"   |   "+item.Path+"   |   "+item.Note);
        }
        return report.ToString();
    }
}
}
