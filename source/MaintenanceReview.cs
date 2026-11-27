using System;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed partial class MaintenancePanel {
    void AddPathMenu(ListView list, Func<ListViewItem,string> pathOf) {
        var menu = new ContextMenuStrip();
        menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) { e.Cancel=list.SelectedIndices.Count != 1; };
        Action copyPath = delegate {
            if (list.SelectedIndices.Count != 1) return;
            try { Clipboard.SetText(pathOf(list.Items[list.SelectedIndices[0]])); }
            catch (Exception ex) { status.Text=ex.Message; }
        };
        var copy = new ToolStripMenuItem("Скопировать путь",null,delegate { copyPath(); }) { ShortcutKeyDisplayString="Ctrl+C" };
        menu.Items.Add(copy);
        list.KeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.KeyData != (Keys.Control | Keys.C)) return;
            e.SuppressKeyPress = true;
            copyPath();
        };
        menu.Items.Add("Показать в Проводнике",null,delegate {
            try {
                if(list==sizes || list==largest) currentMap.CheckVolume();
                ExplorerSelection.Show(pathOf(list.Items[list.SelectedIndices[0]]));
            } catch (Exception ex) { status.Text=ex.Message; }
        });
        list.ContextMenuStrip=menu;
        list.Disposed += delegate { menu.Dispose(); };
    }

    void ExportMap() {
        if (currentMap == null) return;
        using (var dialog = new SaveFileDialog { Filter="Текстовый отчёт|*.txt", FileName="Карта-диска-" + currentMap.Root.Path[0] + ".txt" }) {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try {
                Util.SaveText(dialog.FileName,currentMap.TextReport());
                status.Text="Отчёт сохранён: " + dialog.FileName;
            } catch (Exception ex) { status.Text=ex.Message; }
        }
    }
    readonly TabPage reviewPage = new TabPage("Предпросмотр очистки");
    readonly TableSelector reviewScope = new TableSelector { Width=260, AccessibleName="Категория поиска на диске" };
    readonly ResultTable reviewRows = Results("Категория", "Путь", "Размер");
    readonly Label reviewSummary = new Label { AutoSize=true, Margin=new Padding(4,9,4,7), UseMnemonic=false };
    readonly Label reviewSelection = new Label { AutoSize=true, Margin=new Padding(4,11,8,6), UseMnemonic=false };
    readonly Label emptyReview = new Label { Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleCenter,
        BackColor=SystemColors.Window, ForeColor=SystemColors.WindowText, Padding=new Padding(16), UseMnemonic=false };
    Button reviewAction,showMarked;
    Button markCategory, clearMarks, selectFiles, invertFiles, searchVolume;
    bool hasFileRows;
    DiskPlan diskPlan;
    int checkedCount;
    long checkedBytes;
    bool changingReview;

    void BuildDiskReview() {
        reviewScope.SetItems(DiskOverview.Titles);
        reviewScope.SelectedIndex = 0;
        reviewAction = ActionButton("Проверить выбор…", async () => await ApplyReview());
        markCategory = ActionButton("Отметить категорию", () => {
            if (diskPlan != null && markCategory.Visible && reviewRows.SelectedItems.Count > 0)
                MarkReview(MarkMode.All,((DiskItem)reviewRows.SelectedItems[0].Tag).Title);
        });
        reviewRows.SelectedIndexChanged += delegate {
            markCategory.Enabled = diskPlan != null && markCategory.Visible && reviewRows.SelectedItems.Count == 1;
        };
        reviewRows.AccessibleName = "Результаты анализа диска";
        reviewRows.AccessibleDescription = "Пробел меняет отметку. Ctrl+C копирует путь выделенной строки.";
        reviewRows.Columns[2].TextAlign = HorizontalAlignment.Right;
        reviewRows.Columns.Add("Что произойдёт", 300);
        reviewRows.SizeChanged += delegate { FitReviewColumns(); };
        var marks=ResultTable.MarkButtons(mode=>MarkReview(mode));
        selectFiles=marks[0];clearMarks=marks[1];invertFiles=marks[2];
        selectFiles.AccessibleDescription=invertFiles.AccessibleDescription="Отметить можно все файлы. Действия с папками и системой выбираются по одному.";
        searchVolume = ActionButton("Найти на томе", async () => await SearchDisk(null),true);
        showMarked=ActionButton("В корзину через Проводник…",()=>ReviewInExplorer());
        var top = Bar(new Label { Text="Что искать", AutoSize=true, Margin=new Padding(4,10,4,0) }, reviewScope, searchVolume,showMarked);
        top.Dock = DockStyle.Top;
        var summary = Bar(reviewSummary);
        summary.Dock = DockStyle.Top;
        var footer = Bar(selectFiles,clearMarks,invertFiles,markCategory,reviewSelection,reviewAction);
        footer.Dock = DockStyle.Bottom;
        var body = new Panel { Dock=DockStyle.Fill };
        body.Controls.Add(reviewRows);
        body.Controls.Add(emptyReview);
        emptyReview.BringToFront();
        reviewPage.Controls.Add(body);
        reviewPage.Controls.Add(footer);
        reviewPage.Controls.Add(summary);
        reviewPage.Controls.Add(top);
        diskViews.TabPages.Add(reviewPage);
        reviewScope.SelectedIndexChanged += delegate { ClearReview(); };
        reviewRows.ItemCheck += delegate(object sender, ItemCheckEventArgs e) {
            if (changingReview || diskPlan == null || e.NewValue == e.CurrentValue) return;
            var row = (DiskItem)reviewRows.Items[e.Index].Tag;
            if (row.Action == DiskAction.Information) {
                e.NewValue = CheckState.Unchecked;
                status.Text = row.Note;
                return;
            }
            bool adding = e.NewValue == CheckState.Checked;
            if (adding && checkedCount > 0 && (row.Action != DiskAction.File || selectionAction != DiskAction.File)) {
                e.NewValue = e.CurrentValue;
                status.Text = "Снимите предыдущие отметки. Групповой выбор доступен только для файлов.";
                return;
            }
            checkedCount += adding ? 1 : -1;
            if (row.Action == DiskAction.File) checkedBytes += adding ? row.Bytes : -row.Bytes;
            UpdateReviewSelection(row.Action);
        };
        ClearReview();
    }

    DiskAction selectionAction;

    void FitReviewColumns() {
        int width = reviewRows.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 5;
        if (width < 400) return;
        int category = Math.Max(145, Math.Min(246, width / 5));
        int size = TextRenderer.MeasureText("≥ 9 999,99 ГиБ", reviewRows.Font).Width + 16;
        int path = (width - category - size) * 53 / 100;
        reviewRows.Columns[0].Width=category;
        reviewRows.Columns[1].Width=path;
        reviewRows.Columns[2].Width=size;
        reviewRows.Columns[3].Width=width-category-size-path;
    }

    void UpdateReviewSelection(DiskAction action) {
        selectionAction = action;
        bool any = checkedCount > 0;
        clearMarks.Enabled = reviewAction.Enabled = any;
        showMarked.Visible=reviewScope.SelectedIndex==(int)DiskScope.Downloads || reviewScope.SelectedIndex==(int)DiskScope.AppData;
        showMarked.Enabled=any && action==DiskAction.File;
        selectFiles.Enabled=invertFiles.Enabled=hasFileRows && (!any || action==DiskAction.File);
        reviewSelection.Text = "Выбрано: " + checkedCount.ToString("N0") +
            (any && action == DiskAction.File ? "   ·   " + SpaceUsage.SizeText(checkedBytes) : "");
        reviewAction.Text = !any ? "Проверить выбор…" : action == DiskAction.InspectFolder ? "Просмотреть файлы…" :
            action == DiskAction.File ? "Проверить удаление…" : "Проверить действие…";
    }

    void MarkReview(MarkMode mode,string category=null) {
        if(mode!=MarkMode.None && (!hasFileRows || (checkedCount>0 && selectionAction!=DiskAction.File))) return;
        changingReview=true;
        reviewRows.BeginUpdate();
        try {
            foreach(ListViewItem item in reviewRows.Items) {
                var row=(DiskItem)item.Tag;
                if(mode==MarkMode.None || (row.Action==DiskAction.File && (category==null || row.Title==category)))
                    item.Checked=ResultTable.Marked(mode,item.Checked);
            }
        } finally {reviewRows.EndUpdate();changingReview=false;}
        var selected=reviewRows.CheckedItems.Cast<ListViewItem>().Select(i=>(DiskItem)i.Tag).ToArray();
        checkedCount=selected.Length;
        checkedBytes=selected.Sum(row=>row.Bytes);
        UpdateReviewSelection(DiskAction.File);
    }

    void ClearReview() {
        diskPlan = null;
        reviewRows.Items.Clear();
        hasFileRows=false;
        checkedCount = 0;
        checkedBytes = 0;
        UpdateReviewSelection(DiskAction.File);
        markCategory.Enabled = false;
        markCategory.Visible = reviewScope.SelectedIndex==(int)DiskScope.Caches || reviewScope.SelectedIndex==(int)DiskScope.Downloads;
        reviewSummary.Visible = false;
        reviewRows.Visible = false;
        emptyReview.Text = volumes.SelectedItem == null ? "Выберите доступный локальный диск." :
            "Выберите категорию и нажмите «Найти на томе».";
        emptyReview.Visible = true;
    }

    void DisplayReview(DiskPlan plan) {
        ClearReview();
        changingReview = true;
        reviewRows.BeginUpdate();
        try {
            reviewRows.Items.AddRange(plan.Items.Select(row=>ResultTable.SizeRow(row,2,row.Bytes,row.Title,row.Path,row.SizeText,row.Note)).ToArray());
            hasFileRows=plan.Items.Any(row=>row.Action==DiskAction.File);
            UpdateReviewSelection(DiskAction.File);
            diskPlan = plan;
        } finally { reviewRows.EndUpdate(); changingReview = false; }
        bool partial = plan.Limited || plan.Warnings.Skipped > 0 || plan.Items.Any(r => r.Partial);
        bool filesOnly = plan.Items.Count > 0 && plan.Items.All(r => r.Action == DiskAction.File);
        reviewSummary.Text = (partial ? "Частичный результат" : "Поиск завершён") +
            "   ·   Найдено: " + plan.Items.Count.ToString("N0") +
            (filesOnly ? "   ·   " + SpaceUsage.SizeText(plan.Items.Sum(r => r.Bytes)) : "") +
            (plan.Warnings.Skipped > 0 ? "   ·   Пропущено: " + plan.Warnings.Skipped.ToString("N0") : "");
        reviewSummary.Visible = true;
        emptyReview.Text = partial ? "В проверенной части диска подходящих объектов нет. Подробности — в журнале ниже." :
            "В этой категории ничего не найдено. Можно выбрать другую категорию или диск.";
        emptyReview.Visible = plan.Items.Count == 0;
        reviewRows.Visible = plan.Items.Count > 0;
        status.Text = (plan.AppFolder == null ? "Том " + plan.Root + "   ·   " + reviewScope.Text : "Файлы папки " + plan.AppFolder) +
            (plan.Advisory.Length>0 ? Environment.NewLine + plan.Advisory : "") +
            (plan.Limited ? Environment.NewLine + "Достигнут предел просмотра." : "") +
            (plan.Warnings.Issues.Count > 0 ? Environment.NewLine + String.Join(Environment.NewLine,plan.Warnings.Issues) : "");
    }

    async Task SearchDisk(string appFolder) {
        if (Busy) return;
        var volume = volumes.SelectedItem as Volume;
        ClearReview();
        if (volume == null) return;
        var scope = (DiskScope)reviewScope.SelectedIndex;
        diskViews.SelectedTab = reviewPage;
        emptyReview.Text = "Идёт поиск. Его можно остановить кнопкой внизу окна.";
        await RunScan("Поиск на томе " + volume.Letter + "…", async cancel => {
            var plan = await Task.Run(() => DiskReview.Scan(volume.Letter, scope, cancel, appFolder,volume.VolumeGuid));
            DisplayReview(plan);
        });
        if (diskPlan == null) emptyReview.Text = "Поиск не завершён. Проверьте сообщение в журнале и повторите поиск.";
    }

    void ReviewInExplorer(Action<Form> onPreview=null,Action<DiskItem[]> open=null) {
        var plan=diskPlan;
        if(Busy || plan==null || (plan.Scope!=DiskScope.Downloads && plan.Scope!=DiskScope.AppData)) return;
        var selected=reviewRows.CheckedItems.Cast<ListViewItem>().Select(r=>(DiskItem)r.Tag).ToArray();
        if(selected.Length==0 || selected.Any(r=>r.Action!=DiskAction.File)) return;
        var table=new ResultTable("Отмеченные файлы для Проводника",false,new[]{"Папка","Файл","Размер"},415,330,100);
        table.Items.AddRange(selected.Select(r=>ResultTable.SizeRow(r,2,r.Bytes,Path.GetDirectoryName(r.Path),Path.GetFileName(r.Path),r.SizeText)).ToArray());
        using(var dialog=ResultTable.Dialog("Проверка файлов для корзины",
            "Выберите строку. В Проводнике будут выделены отмеченные файлы из её папки. Проверьте выделение и нажмите Delete для отправки в корзину.",
            table,"Выделить в Проводнике")) {
            if(onPreview!=null) dialog.Shown+=delegate{onPreview(dialog);};
            if(dialog.ShowDialog(this)!=DialogResult.OK || table.SelectedItems.Count!=1) return;
            var group=ExplorerSelection.InFolder(selected,((DiskItem)table.SelectedItems[0].Tag).Path);
            try {
                plan.CheckSelection(group);
                if(open==null) ExplorerSelection.ShowFiles(group); else open(group);
                status.Text="Файлов передано для выделения: "+group.Length+". Действие с файлами выбирается в Проводнике.";
            } catch(Exception ex) {status.Text=ex.Message;}
        }
    }

    async Task ApplyReview(Action<Form> onPreview = null) {
        var plan = diskPlan;
        if (Busy || plan == null) return;
        var selected = reviewRows.CheckedItems.Cast<ListViewItem>().Select(r => (DiskItem)r.Tag).ToArray();
        if (selected.Length == 0) return;
        var first = selected[0];
        if (first.Action == DiskAction.InspectFolder && selected.Length == 1) {
            await SearchDisk(first.Path);
            return;
        }
        string message = first.Action == DiskAction.File ? "Удалить выбранные файлы без корзины (" +
            SpaceUsage.SizeText(selected.Sum(r => r.Bytes)) + ")?" : first.Note;
        string confirmText;
        switch (first.Action) {
            case DiskAction.File: confirmText="Удалить без корзины"; break;
            case DiskAction.RemoveEmptyFolder: confirmText="Удалить пустую папку"; break;
            case DiskAction.WindowsDialog: confirmText="Открыть очистку Windows"; break;
            case DiskAction.Steam: confirmText="Продолжить в Steam"; break;
            case DiskAction.DisableHibernate: confirmText="Отключить гибернацию"; break;
            case DiskAction.EnableHibernate: confirmText="Включить гибернацию"; break;
            default: return;
        }
        var preview=new ResultTable("Выбранные объекты",false,new[]{"Категория","Путь","Размер","Действие"},165,365,100,245);
        preview.Items.AddRange(selected.Select(r=>ResultTable.SizeRow(r,2,r.Bytes,r.Title,r.Path,r.SizeText,r.Note)).ToArray());
        if(ShowPlan("Том "+plan.Root+"   "+message,preview,onPreview,confirmText)!=DialogResult.OK) return;
        ClearReview();
        ClearOverview();
        ClearMap();
        ClearFiles();
        await Run("Выполняется подтверждённое действие…", async () => {
            status.Text = await Task.Run(() => DiskReview.Execute(plan, selected));
            listedVolumes = false;
        });
    }

    DialogResult ShowPlan(string message,ResultTable table,Action<Form> onPreview=null,string confirmText="Удалить без корзины",string alternate=null) {
        using(var dialog=ResultTable.Dialog("Проверка выбранного действия",message+"   Выбрано: "+table.Items.Count,table,confirmText,alternate)) {
            if(onPreview!=null) dialog.Shown+=delegate{onPreview(dialog);};
            return dialog.ShowDialog(this);
        }
    }
}
}
