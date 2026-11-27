using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace WindowsPerformance {
enum MarkMode { All, None, Invert }

sealed class CleanupResults : Panel {
    readonly ListView table;
    readonly string initial;
    readonly bool registry;
    readonly Label summary=new Label {Dock=DockStyle.Top,AutoSize=false,Height=28,TextAlign=ContentAlignment.MiddleLeft,
        BackColor=DesktopStyle.Tint,ForeColor=DesktopStyle.Ink,Padding=new Padding(8,0,0,0)};
    internal int SelectedCount {get;private set;}
    internal int SelectedDiagnostics {get;private set;}
    internal string Summary {get {return summary.Text;}}
    internal CleanupResults(ListView table,string initial,bool registry=false) {
        this.table=table;this.initial=initial;this.registry=registry;Dock=DockStyle.Fill;
        summary.AccessibleName=table.AccessibleName+" — сводка";
        Controls.Add(table);Controls.Add(summary);
        Reset();
    }
    internal void Reset() {SelectedCount=0;SelectedDiagnostics=0;summary.Text=initial;}
    internal void FinishSearch(string empty) {
        if(table.Items.Count==0) summary.Text=empty;
        else SetSelection(0);
    }
    internal void SetSelection(int selected,int diagnostics=0) {
        SelectedCount=selected;
        SelectedDiagnostics=diagnostics;
        if(table.Items.Count>0)
            summary.Text=registry
                ? String.Format("Найдено {0:N0}   ·   Выбрано {1:N0}   ·   Из них к удалению {2:N0}   ·   Только диагностика {3:N0}",
                    table.Items.Count,selected,selected-diagnostics,diagnostics)
                : "Найдено: "+table.Items.Count.ToString("N0")+"     ·     Выбрано для проверки удаления: "+selected.ToString("N0");
    }
}

class ResultTable : ListView {
    int sortedColumn = -1;
    bool ascending;
    internal int SortedColumn { get { return sortedColumn; } }
    internal bool Ascending { get { return ascending; } }
    internal ResultTable(string name, bool checks, string[] headers, params int[] widths) {
        AccessibleName=name;
        Dock=DockStyle.Fill;
        View=View.Details;
        FullRowSelect=true;
        MultiSelect=false;
        CheckBoxes=checks;
        HideSelection=false;
        ShowItemToolTips=true;
        ShowGroups=false;
        DoubleBuffered=true;
        BorderStyle=BorderStyle.FixedSingle;
        BackColor=DesktopStyle.Surface;
        ForeColor=DesktopStyle.Ink;
        for(int i=0;i<headers.Length;i++) Columns.Add(headers[i],widths[i]);
        ColumnClick+=delegate(object sender,ColumnClickEventArgs e){ SortColumn(e.Column); };
    }

    internal void SortColumn(int column) {
        SetOrder(column,sortedColumn!=column || !ascending);
    }
    internal void SetOrder(int column,bool increasing) {
        if(sortedColumn>=0) Columns[sortedColumn].Text=(string)Columns[sortedColumn].Tag;
        ascending=increasing;
        sortedColumn=column;
        var header=Columns[column];
        header.Tag=header.Text;
        header.Text+=(ascending?" ↑":" ↓");
        ApplySort(column,ascending);
    }

    protected virtual void ApplySort(int column,bool ascending) {
        ListViewItemSorter=new RowComparer(column,ascending);
    }
    protected void RestoreSort() {
        if(sortedColumn>=0) ApplySort(sortedColumn,ascending);
    }
    sealed class RowComparer : IComparer {
        readonly int column, direction;
        internal RowComparer(int column,bool ascending) { this.column=column; direction=ascending?1:-1; }
        public int Compare(object left,object right) {
            var a=(ListViewItem)left; var b=(ListViewItem)right;
            var x=a.SubItems[column]; var y=b.SubItems[column];
            var key=x.Tag as IComparable;
            int value;
            if(key!=null && y.Tag!=null && key.GetType()==y.Tag.GetType()) value=key.CompareTo(y.Tag);
            else if(key!=null && y.Tag==null) value=-1;
            else if(key==null && y.Tag!=null) value=1;
            else value=StringComparer.CurrentCultureIgnoreCase.Compare(x.Text,y.Text);
            if(value==0) value=StringComparer.CurrentCultureIgnoreCase.Compare(a.Text,b.Text);
            return direction*Math.Sign(value);
        }
    }

    // Subitem text is for display. A typed key keeps sizes, dates and counts in their true order.
    internal static ListViewItem Row(object model,params string[] cells) {
        var row=new ListViewItem(cells){Tag=model,ToolTipText=String.Join(Environment.NewLine,cells)};
        return row;
    }
    internal static ListViewItem SizeRow(object model,int column,long bytes,params string[] cells) {
        var row=Row(model,cells);
        row.SubItems[column].Tag=bytes;
        return row;
    }
    internal static Button[] MarkButtons(Action<MarkMode> change) {
        return new[]{MarkButton("Выбрать всё",MarkMode.All,change),MarkButton("Снять выбор",MarkMode.None,change),
            MarkButton("Инвертировать",MarkMode.Invert,change)};
    }
    static Button MarkButton(string text,MarkMode mode,Action<MarkMode> change) {
        var button=new Button{Text=text,AutoSize=true,Height=32,MinimumSize=new Size(0,32)};
        DesktopStyle.ButtonStyle(button);
        button.Click+=delegate{change(mode);};
        return button;
    }
    internal static bool Marked(MarkMode mode,bool current) {
        return mode==MarkMode.All || (mode==MarkMode.Invert && !current);
    }
    internal static Form Dialog(string title,string message,ResultTable table,string confirm=null,string alternate=null) {
        var dialog=new Form{Text=title,Size=new Size(960,535),MinimumSize=new Size(540,310),
            StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,MinimizeBox=false,Font=SystemFonts.MessageBoxFont,
            Icon=DesktopStyle.AppIcon,BackColor=DesktopStyle.Canvas,ForeColor=DesktopStyle.Ink};
        var grid=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),RowCount=4,ColumnCount=1};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute,73));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var prompt=new Label{Text=message,AutoSize=true,UseMnemonic=false,Margin=new Padding(3,4,3,8),
            BackColor=DesktopStyle.Surface,Padding=new Padding(10,7,10,7),Dock=DockStyle.Fill};
        grid.ClientSizeChanged+=delegate{prompt.MaximumSize=new Size(Math.Max(1,grid.ClientSize.Width-grid.Padding.Horizontal-8),0);};
        grid.Controls.Add(prompt,0,0);
        grid.Controls.Add(table,0,1);
        var details=new TextBox {Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,WordWrap=true,ScrollBars=ScrollBars.Vertical,
            AccessibleName="Полные данные строки",BackColor=DesktopStyle.Surface,BorderStyle=BorderStyle.FixedSingle};
        table.SelectedIndexChanged+=delegate {
            if(table.SelectedItems.Count==0){details.Clear();return;}
            var row=table.SelectedItems[0];
            details.Text=String.Join(Environment.NewLine,table.Columns.Cast<ColumnHeader>().Select((c,i)=>(c.Tag as string??c.Text)+"   "+row.SubItems[i].Text));
        };
        grid.Controls.Add(details,0,2);
        dialog.Shown+=delegate {if(table.Items.Count>0) table.Items[0].Selected=true;};
        var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,FlowDirection=FlowDirection.RightToLeft};
        var close=new Button{Text=confirm==null?"Закрыть":"Отмена",AutoSize=true,Height=32,DialogResult=DialogResult.Cancel};
        bar.Controls.Add(close);
        if(confirm!=null) bar.Controls.Add(new Button{Text=confirm,AutoSize=true,Height=32,DialogResult=DialogResult.OK});
        if(alternate!=null) bar.Controls.Add(new Button{Text=alternate,AutoSize=true,Height=32,DialogResult=DialogResult.No});
        foreach(Button b in bar.Controls) {
            b.MinimumSize=new Size(92,32);
            DesktopStyle.ButtonStyle(b,b==close);
        }
        grid.Controls.Add(bar,0,3);
        dialog.Controls.Add(grid);
        dialog.AcceptButton=close; dialog.CancelButton=close; dialog.ActiveControl=close;
        return dialog;
    }
}

// The disk map can contain tens of thousands of siblings. Sort all measured rows in memory and render on demand.
sealed class FolderTable : ResultTable {
    FolderUsage[] rows=new FolderUsage[0];
    internal FolderTable():base("Папки на карте диска",false,new[]{"Папка","Размер"},740,130) {
        VirtualMode=true;
        RetrieveVirtualItem+=delegate(object sender,RetrieveVirtualItemEventArgs e) {
            var f=rows[e.ItemIndex];
            e.Item=SizeRow(f,1,f.Measured?f.Bytes:-1,System.IO.Path.GetFileName(f.Path),f.SizeLabel);
            e.Item.ToolTipText=f.Path;
        };
    }
    internal void Display(FolderUsage folder) {
        SelectedIndices.Clear();
        VirtualListSize=0;
        rows=folder==null?new FolderUsage[0]:folder.Children.ToArray();
        RestoreSort();
        VirtualListSize=rows.Length;
        Invalidate();
    }
    protected override void ApplySort(int column,bool ascending) {
        var selected=SelectedIndices.Count==1?rows[SelectedIndices[0]]:null;
        Array.Sort(rows,(a,b)=>{
            int value=column==1?(a.Measured?a.Bytes:-1).CompareTo(b.Measured?b.Bytes:-1):0;
            if(value==0) value=StringComparer.CurrentCultureIgnoreCase.Compare(a.Path,b.Path);
            return ascending?Math.Sign(value):-Math.Sign(value);
        });
        if(selected!=null) {
            SelectedIndices.Clear();
            int index=Array.IndexOf(rows,selected);
            Items[index].Selected=true;
            Items[index].Focused=true;
            EnsureVisible(index);
        }
        Invalidate();
    }
}

// Single-choice controls stay compact. The open picker is a sortable, keyboard-accessible table.
sealed class TableSelector : Button {
    readonly List<object> items=new List<object>();
    object selected;
    ToolStripDropDown popup;
    int sortColumn=-1;
    bool ascending;
    internal event EventHandler SelectedIndexChanged;
    internal Func<ResultTable> CreateTable;
    internal Func<object,ListViewItem> CreateRow;
    internal IList<object> Items { get { return items.AsReadOnly(); } }
    internal TableSelector() {
        DesktopStyle.ButtonStyle(this);
        TextAlign=ContentAlignment.MiddleLeft;
        AutoEllipsis=true;
        Padding=new Padding(3,0,16,0);
        Height=29;
        UseMnemonic=false;
        AccessibleRole=AccessibleRole.ComboBox;
    }
    internal object SelectedItem {
        get { return selected; }
        set {
            if(value!=null && !items.Contains(value)) throw new ArgumentException("Выберите строку таблицы.");
            if(Object.Equals(selected,value)) return;
            selected=value;
            Text=value==null?"":value.ToString();
            if(SelectedIndexChanged!=null) SelectedIndexChanged(this,EventArgs.Empty);
        }
    }
    internal int SelectedIndex {
        get { return items.IndexOf(selected); }
        set { SelectedItem=value<0?null:items[value]; }
    }
    internal void SetItems(IEnumerable<object> values,object selection=null) {
        if(popup!=null && popup.Visible) popup.Close();
        items.Clear();
        items.AddRange(values);
        SelectedItem=selection;
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        int x=ClientSize.Width-13,y=ClientSize.Height/2-1;
        e.Graphics.FillPolygon(Enabled?SystemBrushes.ControlText:SystemBrushes.GrayText,
            new[]{new Point(x-4,y),new Point(x+4,y),new Point(x,y+4)});
    }
    internal ResultTable OptionsTable() {
        var table=CreateTable!=null?CreateTable():new ResultTable(AccessibleName,false,new[]{AccessibleName},Math.Max(240,Width-8));
        table.Items.AddRange(items.Select(item=>CreateRow!=null?CreateRow(item):ResultTable.Row(item,item.ToString())).ToArray());
        return table;
    }
    protected override void OnClick(EventArgs e) {
        base.OnClick(e);
        OpenChoices();
    }
    internal ResultTable OpenChoices() {
        if(items.Count==0 || (popup!=null && popup.Visible)) return null;
        if(popup!=null) popup.Dispose();
        var table=OptionsTable();
        var menu=new ToolStripDropDown{Padding=Padding.Empty,AutoClose=true};
        popup=menu;
        if(sortColumn>=0 && sortColumn<table.Columns.Count) table.SetOrder(sortColumn,ascending);
        menu.Closed+=delegate {sortColumn=table.SortedColumn;ascending=table.Ascending;};
        table.Dock=DockStyle.None;
        var screen=Screen.FromControl(this).WorkingArea;
        int width=Math.Min(screen.Width-20,Math.Max(Width,table.Columns.Cast<ColumnHeader>().Sum(c=>c.Width)+SystemInformation.VerticalScrollBarWidth+5));
        var host=new ToolStripControlHost(table){AutoSize=false,Padding=Padding.Empty,Margin=Padding.Empty,
            Size=new Size(width,Math.Min(screen.Height/2,Math.Max(64,32+(Font.Height+6)*Math.Min(items.Count,10))))};
        menu.Items.Add(host);
        table.MouseClick+=delegate(object sender,MouseEventArgs a){if(a.Button==MouseButtons.Left && table.GetItemAt(a.X,a.Y)!=null) AcceptChoice(table);};
        table.KeyDown+=delegate(object sender,KeyEventArgs a){
            if(a.KeyCode==Keys.Enter){a.SuppressKeyPress=true;AcceptChoice(table);}
            if(a.KeyCode==Keys.Escape){a.SuppressKeyPress=true;menu.Close();}
        };
        menu.Show(this,new Point(0,Height));
        var row=table.Items.Cast<ListViewItem>().FirstOrDefault(i=>Object.Equals(i.Tag,selected));
        if(row!=null){row.Selected=true;row.Focused=true;row.EnsureVisible();}
        table.Focus();
        return table;
    }
    internal void AcceptChoice(ResultTable table) {
        if(popup==null || !popup.Visible || table.SelectedItems.Count!=1) return;
        object item=table.SelectedItems[0].Tag;
        popup.Close();
        SelectedItem=item;
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys keys) {
        if(keys==Keys.F4 || keys==(Keys.Alt|Keys.Down) || keys==Keys.Down){PerformClick();return true;}
        return base.ProcessCmdKey(ref msg,keys);
    }
    protected override void Dispose(bool disposing) {
        if(disposing && popup!=null) popup.Dispose();
        base.Dispose(disposing);
    }
}
}
