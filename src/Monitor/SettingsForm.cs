// Окно настроек отправки: приёмник по ZeroTier и Telegram.
using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

class SettingsForm : Form
{
    // ZeroTier
    readonly TextBox tbAddr = new TextBox();
    readonly TextBox tbKey = new TextBox();
    readonly Label lbZt = new Label();
    // Telegram
    readonly TextBox tbToken = new TextBox();
    readonly TextBox tbChat = new TextBox();
    readonly CheckBox cbCrit = new CheckBox();
    readonly CheckBox cbCrash = new CheckBox();
    readonly Label lbTg = new Label();

    public TgConfig ResultTg;
    public ZtConfig ResultZt;

    public SettingsForm(TgConfig tg, ZtConfig zt)
    {
        Text = "HW Monitor — куда отправлять отчёты";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 340);
        Font = new Font("Segoe UI", 9f);
        TopMost = true;

        var tabs = new TabControl();
        tabs.SetBounds(8, 8, 464, 286);
        var tpZt = new TabPage("Приёмник (ZeroTier)");
        var tpTg = new TabPage("Telegram");
        tabs.TabPages.Add(tpZt);
        tabs.TabPages.Add(tpTg);

        // ---- ZeroTier ----
        var zInfo = new Label
        {
            Left = 8, Top = 8, Width = 440, Height = 64,
            Text = "На компьютере, куда слать отчёты, запусти HWReceiver.exe. В его меню «Адрес и ключ» " +
                   "покажет, что вписать сюда. Оба компьютера должны быть в одной сети ZeroTier. " +
                   "Монитор будет слать пульс раз в минуту, критические события сразу и отчёт после сбоя."
        };
        var l1 = new Label { Left = 8, Top = 80, Width = 440, Text = "Адрес приёмника (ZeroTier IP:порт), например 10.147.17.5:" + ZtProtocol.DefaultPort };
        tbAddr.SetBounds(8, 100, 300, 23);
        tbAddr.Text = zt.Address;
        var l2 = new Label { Left = 8, Top = 130, Width = 440, Text = "Ключ доступа:" };
        tbKey.SetBounds(8, 150, 300, 23);
        tbKey.Text = zt.Key;
        var btZt = new Button { Text = "Проверить связь" };
        btZt.SetBounds(8, 186, 150, 28);
        btZt.Click += (s, e) => TestZt(btZt);
        lbZt.SetBounds(166, 182, 286, 70);
        tpZt.Controls.AddRange(new Control[] { zInfo, l1, tbAddr, l2, tbKey, btZt, lbZt });

        // ---- Telegram ----
        var tInfo = new Label
        {
            Left = 8, Top = 8, Width = 440, Height = 48,
            Text = "Бот от @BotFather. Тот, кому слать отчёты, пишет боту /start, затем здесь жми «Найти chat_id». " +
                   "Токен хранится только на этом компьютере."
        };
        var l3 = new Label { Left = 8, Top = 60, Width = 440, Text = "Токен бота:" };
        tbToken.SetBounds(8, 80, 440, 23);
        tbToken.UseSystemPasswordChar = true;
        tbToken.Text = tg.Token;
        var l4 = new Label { Left = 8, Top = 108, Width = 440, Text = "chat_id (кому слать):" };
        tbChat.SetBounds(8, 128, 200, 23);
        tbChat.Text = tg.ChatId;
        var btFind = new Button { Text = "Найти chat_id" };
        btFind.SetBounds(216, 126, 130, 27);
        btFind.Click += (s, e) => FindChat(btFind);
        cbCrit.SetBounds(8, 160, 440, 22);
        cbCrit.Text = "Присылать критические события (не чаще раза в 2 минуты)";
        cbCrit.Checked = tg.SendCrit;
        cbCrash.SetBounds(8, 182, 440, 22);
        cbCrash.Text = "Присылать отчёт с логами после внезапного выключения";
        cbCrash.Checked = tg.SendCrash;
        var btTg = new Button { Text = "Отправить тест" };
        btTg.SetBounds(8, 212, 150, 28);
        btTg.Click += (s, e) => TestTg(btTg);
        lbTg.SetBounds(166, 208, 286, 44);
        tpTg.Controls.AddRange(new Control[] { tInfo, l3, tbToken, l4, tbChat, btFind, cbCrit, cbCrash, btTg, lbTg });

        var ok = new Button { Text = "Сохранить", DialogResult = DialogResult.OK };
        ok.SetBounds(286, 302, 90, 28);
        ok.Click += (s, e) => { ResultTg = CollectTg(); ResultZt = CollectZt(); };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel };
        cancel.SetBounds(382, 302, 90, 28);
        AcceptButton = ok; CancelButton = cancel;
        var hint = new Label { Left = 10, Top = 308, Width = 270, Text = "Можно включить оба канала сразу.", ForeColor = SystemColors.GrayText };

        Controls.AddRange(new Control[] { tabs, hint, ok, cancel });
    }

    TgConfig CollectTg()
    {
        var c = new TgConfig();
        c.Token = tbToken.Text.Trim();
        c.ChatId = tbChat.Text.Trim();
        c.SendCrit = cbCrit.Checked;
        c.SendCrash = cbCrash.Checked;
        return c;
    }

    ZtConfig CollectZt()
    {
        var c = new ZtConfig();
        c.Address = tbAddr.Text.Trim();
        c.Key = tbKey.Text.Trim();
        return c;
    }

    void Run(Button bt, Label lb, string busy, Func<string> work)
    {
        bt.Enabled = false;
        lb.ForeColor = SystemColors.ControlText;
        lb.Text = busy;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string okText = null, err = null;
            try { okText = work(); }
            catch (Exception ex) { err = ex.Message; }
            try
            {
                BeginInvoke((Action)(() =>
                {
                    bt.Enabled = true;
                    lb.ForeColor = err == null ? Color.DarkGreen : Color.DarkRed;
                    lb.Text = err ?? okText;
                }));
            }
            catch { }
        });
    }

    void TestZt(Button bt)
    {
        ZtConfig c = CollectZt();
        if (!c.IsSet) { lbZt.ForeColor = Color.DarkRed; lbZt.Text = "Заполни адрес и ключ."; return; }
        Run(bt, lbZt, "Проверяю...", () =>
        {
            var n = new ZtNotifier(c);
            string ver = n.Ping().Trim();
            n.SendText("✅ HW Monitor v" + Program.VersionText + " на " + Environment.MachineName + " подключён.");
            return "Связь есть, приёмник " + (ver.Length > 0 ? ver : "") + ". На том компьютере должно всплыть уведомление.";
        });
    }

    void TestTg(Button bt)
    {
        TgConfig c = CollectTg();
        if (!c.IsSet) { lbTg.ForeColor = Color.DarkRed; lbTg.Text = "Заполни токен и chat_id."; return; }
        Run(bt, lbTg, "Отправляю...", () =>
        {
            Telegram.SendMessage(c, "✅ HW Monitor v" + Program.VersionText + " на " + Environment.MachineName + " подключён.");
            return "Пришло? Значит всё работает.";
        });
    }

    void FindChat(Button bt)
    {
        string token = tbToken.Text.Trim();
        if (token.Length == 0) { lbTg.ForeColor = Color.DarkRed; lbTg.Text = "Сначала вставь токен."; return; }
        Run(bt, lbTg, "Ищу...", () =>
        {
            string id = Telegram.FindChatId(token);
            if (id == null) throw new Exception("Никто ещё не писал боту. Напиши ему /start и нажми снова.");
            BeginInvoke((Action)(() => tbChat.Text = id));
            return "Нашёл. Теперь «Отправить тест».";
        });
    }
}
