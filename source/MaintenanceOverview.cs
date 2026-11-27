using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed partial class MaintenancePanel {
    readonly TabPage overviewPage=new TabPage("Обзор тома");
    readonly ResultTable overviewRows=new ResultTable("Сводка по категориям",false,
        new[]{"Категория","Объектов","Объём","Результат"},245,95,130,305);
    Button scanOverview,openCategory,saveOverview;
    DiskOverview overview;

    void BuildOverview() {
        scanOverview=ActionButton("Проверить все категории",async ()=>await ScanOverview(),true);
        openCategory=ActionButton("Открыть категорию…",async ()=>await OpenOverviewCategory());
        saveOverview=ActionButton("Сохранить отчёт…",ExportOverview);
        overviewRows.Columns[1].TextAlign=overviewRows.Columns[2].TextAlign=HorizontalAlignment.Right;
        overviewRows.SelectedIndexChanged+=delegate {openCategory.Enabled=overviewRows.SelectedItems.Count==1;};
        overviewRows.ItemActivate+=async delegate {await OpenOverviewCategory();};
        var bar=Bar(scanOverview,openCategory,saveOverview);
        bar.Dock=DockStyle.Top;
        overviewPage.Controls.Add(overviewRows);
        overviewPage.Controls.Add(bar);
        diskViews.TabPages.Add(overviewPage);
        ClearOverview();
    }

    void ClearOverview() {
        overview=null;
        overviewRows.Items.Clear();
        openCategory.Enabled=saveOverview.Enabled=false;
    }

    void DisplayOverview(DiskOverview result) {
        ClearOverview();
        foreach(var category in result.Categories) {
            var row=ResultTable.SizeRow(category,2,category.Error!=null ? -1 : category.Bytes,
                DiskOverview.Titles[(int)category.Scope],category.Error!=null ? "—" : category.Count.ToString("N0"),category.SizeLabel,category.State);
            row.SubItems[1].Tag=category.Error!=null ? -1 : category.Count;
            overviewRows.Items.Add(row);
        }
        overview=result;
        saveOverview.Enabled=true;
        status.Text="Том "+result.Root+"   ·   Свободно "+SpaceUsage.SizeText(result.Free)+" из "+SpaceUsage.SizeText(result.Total)+
            ". Выберите категорию, чтобы проверить конкретные объекты.";
    }

    internal async Task ReviewSystemVolume() {
        if(Busy) return;
        // Load before changing tabs so the tab-change handler does not start a competing refresh.
        if(!listedVolumes) await LoadVolumes();
        tabs.SelectedIndex=2;
        var drive=Path.GetPathRoot(Environment.SystemDirectory).Substring(0,2);
        var volume=volumes.Items.OfType<Volume>().FirstOrDefault(v=>v.Letter==drive);
        if(volume==null) { status.Text="Системный том недоступен."; return; }
        volumes.SelectedItem=volume;
        diskViews.SelectedTab=overviewPage;
        await ScanOverview();
    }

    async Task ScanOverview() {
        var volume=volumes.SelectedItem as Volume;
        if(Busy || volume==null) return;
        ClearOverview();
        ClearReview();
        await RunScan("Начат обзор тома "+volume.Letter,async token=>{
            var progress=new Progress<string>(category=>{ if(Busy && !IsDisposed && !token.IsCancellationRequested) status.Text="Проверяется: "+category; });
            var result=await Task.Run(()=>DiskOverview.Scan(volume.Letter,token,progress,volume.VolumeGuid));
            token.ThrowIfCancellationRequested();
            DisplayOverview(result);
        });
    }

    async Task OpenOverviewCategory() {
        if(Busy || overview==null || overviewRows.SelectedItems.Count!=1) return;
        var category=(DiskCategoryResult)overviewRows.SelectedItems[0].Tag;
        reviewScope.SelectedIndex=(int)category.Scope;
        await SearchDisk(null);
    }

    void ExportOverview() {
        if(overview==null) return;
        using(var dialog=new SaveFileDialog {Filter="Текстовый отчёт|*.txt",FileName="Обзор-тома-"+overview.Root[0]+".txt"}) {
            if(dialog.ShowDialog(this)!=DialogResult.OK) return;
            try { Util.SaveText(dialog.FileName,overview.TextReport()); status.Text="Отчёт сохранён: "+dialog.FileName; }
            catch(Exception ex) { status.Text=ex.Message; }
        }
    }
}
}
