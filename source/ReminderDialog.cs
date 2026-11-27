using System;
using System.Drawing;
using System.Windows.Forms;

namespace WindowsPerformance {
sealed class ReminderDialog : Form {
    readonly ResultTable settings=new ResultTable("Режимы напоминаний",true,new[]{"Параметр","Когда срабатывает"},225,545);
    readonly NumericUpDown threshold=new NumericUpDown {Minimum=1,Maximum=500,Width=70,AccessibleName="Порог свободного места, ГиБ"};
    readonly TableSelector interval=new TableSelector {Width=92,AccessibleName="Интервал проверки, минут"};
    readonly ListViewItem tray,startup,low,weekly;
    internal bool Startup {get {return startup.Checked;}}
    internal ReminderOptions Options {
        get {return new ReminderOptions {Tray=tray.Checked || Startup,LowSpace=low.Checked,Weekly=weekly.Checked,
            ThresholdGiB=(int)threshold.Value,IntervalMinutes=interval.SelectedIndex==0 ? 30 : 60};}
    }

    internal ReminderDialog(ReminderOptions current,bool registered) {
        Text="Напоминания о диске";
        Icon=DesktopStyle.AppIcon;BackColor=DesktopStyle.Canvas;ForeColor=DesktopStyle.Ink;
        StartPosition=FormStartPosition.CenterParent; ShowInTaskbar=false;
        Size=new Size(855,398); MinimumSize=new Size(710,345);
        Font=SystemFonts.MessageBoxFont;
        var grid=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=5};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        for(int i=0;i<3;i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(new Label {AutoSize=true,Text="Уведомление открывает новый анализ системного тома. Напоминания приходят не чаще раза в сутки."},0,0);
        grid.Controls.Add(settings,0,1);
        tray=Add("Сворачивать в трей","При закрытии окна. Команда «Выход» в меню значка завершает программу.",current.Tray);
        startup=Add("Запускать с Windows","При входе в систему, со значком в трее. Включает сворачивание в трей.",registered);
        low=Add("Мало свободного места","Проверять доступное место на системном диске с выбранным интервалом.",current.LowSpace);
        weekly=Add("Еженедельная проверка кэшей","Через неделю, при питании от сети и после 5 минут простоя. Порог напоминания — 1 ГиБ.",current.Weekly);
        var marks=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true};
        marks.Controls.AddRange(ResultTable.MarkButtons(mode=>{
            foreach(ListViewItem row in settings.Items) row.Checked=ResultTable.Marked(mode,row.Checked);
        }));
        grid.Controls.Add(marks,0,2);
        threshold.Value=current.ThresholdGiB;
        interval.SetItems(new[]{"30","60"}); interval.SelectedIndex=current.IntervalMinutes==30 ? 0 : 1;
        var fields=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true};
        fields.Controls.AddRange(new Control[]{new Label{Text="Порог, ГиБ",AutoSize=true,Margin=new Padding(3,7,4,3)},threshold,
            new Label{Text="Интервал, минут",AutoSize=true,Margin=new Padding(12,7,4,3)},interval});
        grid.Controls.Add(fields,0,3);
        var buttons=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,FlowDirection=FlowDirection.RightToLeft};
        var cancel=new Button {Text="Отмена",AutoSize=true,DialogResult=DialogResult.Cancel};
        var save=new Button {Text="Сохранить",AutoSize=true,DialogResult=DialogResult.OK};
        DesktopStyle.ButtonStyle(cancel);DesktopStyle.ButtonStyle(save,true);
        buttons.Controls.AddRange(new Control[]{cancel,save});
        grid.Controls.Add(buttons,0,4); Controls.Add(grid);
        CancelButton=cancel; AcceptButton=save;
    }
    ListViewItem Add(string title,string detail,bool value) {
        var row=ResultTable.Row(null,title,detail);
        settings.Items.Add(row); row.Checked=value; return row;
    }
}
}
