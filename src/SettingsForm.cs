// Окно настроек отправки в Telegram.
using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

class SettingsForm : Form
{
    readonly TextBox tbToken = new TextBox();
    readonly TextBox tbChat = new TextBox();
    readonly CheckBox cbCrit = new CheckBox();
    readonly CheckBox cbCrash = new CheckBox();
    readonly Button btTest = new Button();
    readonly Label lbResult = new Label();
    public TgConfig Result;

    public SettingsForm(TgConfig c)
    {
        Text = "HW Monitor — отправка в Telegram";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 300);
        Font = new Font("Segoe UI", 9f);
        TopMost = true;

        var info = new Label
        {
            Left = 12, Top = 10, Width = 436, Height = 48,
            Text = "Создай бота у @BotFather. Тот, кому слать логи, пишет боту /start, потом здесь жми «Найти chat_id». " +
                   "Токен хранится только на этом компьютере (C:\\HWMonitor\\telegram.ini)."
        };
        var l1 = new Label { Left = 12, Top = 66, Width = 436, Text = "Токен бота:" };
        tbToken.SetBounds(12, 86, 436, 23);
        tbToken.UseSystemPasswordChar = true;
        tbToken.Text = c.Token;
        var l2 = new Label { Left = 12, Top = 116, Width = 436, Text = "chat_id (кому слать):" };
        tbChat.SetBounds(12, 136, 200, 23);
        tbChat.Text = c.ChatId;
        var btFind = new Button { Text = "Найти chat_id" };
        btFind.SetBounds(220, 134, 130, 27);
        btFind.Click += (s, e) => FindChat(btFind);
        cbCrit.SetBounds(12, 170, 436, 22);
        cbCrit.Text = "Сразу присылать критические события (ошибки видеокарты, синие экраны)";
        cbCrit.Checked = c.SendCrit;
        cbCrash.SetBounds(12, 194, 436, 22);
        cbCrash.Text = "Присылать отчёт с логами после внезапного выключения";
        cbCrash.Checked = c.SendCrash;

        btTest.SetBounds(12, 226, 160, 28);
        btTest.Text = "Отправить тест";
        btTest.Click += (s, e) => Test();
        lbResult.SetBounds(180, 226, 268, 32);

        var ok = new Button { Text = "Сохранить", DialogResult = DialogResult.OK };
        ok.SetBounds(262, 262, 90, 28);
        ok.Click += (s, e) => { Result = Collect(); };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel };
        cancel.SetBounds(358, 262, 90, 28);
        AcceptButton = ok; CancelButton = cancel;

        Controls.AddRange(new Control[] { info, l1, tbToken, l2, tbChat, btFind, cbCrit, cbCrash, btTest, lbResult, ok, cancel });
    }

    TgConfig Collect()
    {
        var c = new TgConfig();
        c.Token = tbToken.Text.Trim();
        c.ChatId = tbChat.Text.Trim();
        c.SendCrit = cbCrit.Checked;
        c.SendCrash = cbCrash.Checked;
        return c;
    }

    void FindChat(Button bt)
    {
        string token = tbToken.Text.Trim();
        if (token.Length == 0) { lbResult.ForeColor = Color.DarkRed; lbResult.Text = "Сначала вставь токен."; return; }
        bt.Enabled = false;
        lbResult.ForeColor = SystemColors.ControlText;
        lbResult.Text = "Ищу...";
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string id = null, err = null;
            try { id = Telegram.FindChatId(token); }
            catch (Exception ex) { err = ex.Message; }
            try
            {
                BeginInvoke((Action)(() =>
                {
                    bt.Enabled = true;
                    if (id != null) { tbChat.Text = id; lbResult.ForeColor = Color.DarkGreen; lbResult.Text = "Нашёл. Теперь «Отправить тест»."; }
                    else { lbResult.ForeColor = Color.DarkRed; lbResult.Text = err ?? "Никто ещё не писал боту. Напиши ему /start и нажми снова."; }
                }));
            }
            catch { }
        });
    }

    void Test()
    {
        TgConfig c = Collect();
        if (!c.IsSet) { lbResult.ForeColor = Color.DarkRed; lbResult.Text = "Заполни оба поля."; return; }
        btTest.Enabled = false;
        lbResult.ForeColor = SystemColors.ControlText;
        lbResult.Text = "Отправляю...";
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string err = null;
            try { Telegram.SendMessage(c, "✅ HW Monitor v" + Program.VersionText + " на " + Environment.MachineName + " подключён."); }
            catch (Exception ex) { err = ex.Message; }
            try
            {
                BeginInvoke((Action)(() =>
                {
                    btTest.Enabled = true;
                    lbResult.ForeColor = err == null ? Color.DarkGreen : Color.DarkRed;
                    lbResult.Text = err == null ? "Пришло? Значит всё работает." : err;
                }));
            }
            catch { }
        });
    }
}
