using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// The consent page for desktop operations. It says exactly what can happen to which item, how to take it back
    /// and how to restore positions; nothing is granted until you tick the items, tick "我已了解" and press 确认授权.
    /// </summary>
    internal sealed class DesktopConsentForm : Form
    {
        private readonly DataGridView _grid;
        private readonly CheckBox _auto, _agree;
        private readonly Button _ok;
        private readonly List<DesktopIcon> _icons;
        private readonly string _deviceId;

        public DesktopConsentForm(DesktopOpsSettings ops, DesktopSnapshot snap, string deviceId)
        {
            _deviceId = deviceId;
            Text = "桌面图标操作授权 - date and ai";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(760, 680);
            MinimumSize = new Size(620, 520);
            TopMost = true;
            bool active = ops.Consented && string.Equals(ops.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);

            var intro = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = 250, Padding = new Padding(12, 10, 12, 4),
                Text = "默认情况下角色只读取图标位置、走过去看看，不会碰任何图标。在这里勾选后：\r\n"
                     + "• 移动：角色可以把勾选的图标沿同一行推到旁边 1–2 格的空位。（提示：桌面右键 → 查看 里取消“将图标与网格对齐”，才能看到图标跟着她的手连续移动；开着网格时会一格一格地跳。）每次移动前都会记下原位置，"
                     + "托盘菜单“桌面图标操作 → 恢复被挪动的图标”可以一键放回（如果你后来自己又挪过，会先问你）。\r\n"
                     + "• 打开：角色走过去双击它（等于你双击它）。能勾的只有快捷方式、文件夹和图片 / 文档 / 音乐 / 视频这类“看的”文件，"
                     + "程序、脚本、安装包、压缩包勾不了。默认每次都先举手问你；勾了“不用问”的，你让她去打开时直接打开。\r\n"
                     + "• 自由活动（下面单独勾选）：她们空闲时会自己从这张名单里挑一个，推一推“可以移动”的，"
                     + "或者打开勾了“不用问”的看一看（自己去打开最多 30 分钟一次）；没勾“不用问”的她不会自己去开。"
                     + "她自己推走的图标默认 10 分钟后会推回原位，推回去之前不推新的（托盘“推完放回去”里可以改或关掉）。\r\n"
                     + "• 不会做：删除图标、改快捷方式、动没勾选的图标、操作其他程序的窗口。模型生成的计划不能打开任何程序，"
                     + "也不能绕过这里的勾选。\r\n"
                     + "• 随时撤销：托盘菜单“桌面图标操作 → 立即撤销全部桌面操作权限”，撤销后正在进行的操作马上停止，"
                     + "原位置记录保留。",
            };

            _icons = snap.Icons.Where(i => !string.IsNullOrEmpty(i.ParsingName))
                .OrderBy(i => DesktopGate.IsShortcut(i.ParsingName) ? 0 : DesktopGate.CanOpen(i.ParsingName) ? 1 : 2).ThenBy(i => i.Name).ToList();
            _grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle,
            };
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "桌面图标", ReadOnly = true, FillWeight = 46 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "可以移动", FillWeight = 18 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "可以打开（先问我）", FillWeight = 22 });
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "打开时不用问（自由活动可自己开）", FillWeight = 18 });
            foreach (var icon in _icons)
            {
                var g = active ? ops.GrantFor(icon.ParsingName) : null;
                int row = _grid.Rows.Add(icon.Name, g != null && g.Move, g != null && g.Open, g != null && g.AutoOpen);
                if (!DesktopGate.CanOpen(icon.ParsingName))
                {
                    _grid.Rows[row].Cells[2].ReadOnly = true; _grid.Rows[row].Cells[3].ReadOnly = true;
                    _grid.Rows[row].Cells[2].Style.BackColor = _grid.Rows[row].Cells[3].Style.BackColor = SystemColors.Control;
                    _grid.Rows[row].Cells[0].ToolTipText = "程序、脚本、压缩包等不能让角色打开，只能授权移动";
                }
            }
            _grid.CurrentCellDirtyStateChanged += (s, e) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            _grid.CellValueChanged += (s, e) =>
            {
                if (e.RowIndex < 0) return;
                var r = _grid.Rows[e.RowIndex];
                if (e.ColumnIndex == 3 && Checked(r, 3)) r.Cells[2].Value = true;       // auto-open implies open
                if (e.ColumnIndex == 2 && !Checked(r, 2)) r.Cells[3].Value = false;
            };

            var notes = new List<string>();
            if (snap.Error != null) notes.Add("读不到桌面（" + snap.Error + "），现在没法选图标。");
            if (snap.AutoArrange) notes.Add("桌面开着“自动排列图标”，移动会被拒绝（桌面右键 → 查看 里可以关掉）。");
            if (snap.SnapToGrid) notes.Add("桌面开着“将图标与网格对齐”：推的时候图标会一格一格地跳。想看到图标跟着她的手连续移动，在桌面右键 → 查看 里取消“将图标与网格对齐”。");
            if (Screen.AllScreens.Length > 1) notes.Add("有多块屏幕：角色只在图标所在的那块屏幕里推它，不会推到另一块屏幕。");
            if (_icons.Any(i => (i.ParsingName ?? "").IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0))
                notes.Add("桌面在 OneDrive 里：图标位置只在本机生效，其他电脑不受影响。");
            if (ops.Consented && !active) notes.Add("之前的授权来自另一台设备或旧设置，已失效；这里需要重新勾选确认。");
            var noteLabel = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = notes.Count == 0 ? 0 : 22 * notes.Count + 8, Padding = new Padding(12, 4, 12, 0), ForeColor = Color.SaddleBrown, Text = string.Join("\r\n", notes) };

            _auto = new CheckBox { Text = "自由活动：空闲时角色自己从名单里挑图标推一推、打开看看（不勾：只在你从菜单让她做时才做）", AutoSize = true, Checked = active && ops.FreeRoam, Margin = new Padding(12, 6, 6, 2) };
            _agree = new CheckBox { Text = "我已了解上面的说明，在这台电脑上授权勾选的操作", AutoSize = true, Margin = new Padding(12, 2, 6, 6), Font = new Font(Font, FontStyle.Bold) };
            _ok = new Button { Text = "确认授权", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            _agree.CheckedChanged += (s, e) => _ok.Enabled = _agree.Checked;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_ok);
            var checks = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            checks.Controls.Add(_auto);
            checks.Controls.Add(_agree);
            var gridHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 12, 6) };
            gridHost.Controls.Add(_grid);

            Controls.Add(gridHost);
            Controls.Add(noteLabel);
            Controls.Add(checks);
            Controls.Add(buttons);
            Controls.Add(intro);
            AcceptButton = _ok;
            CancelButton = cancel;
        }

        private static bool Checked(DataGridViewRow r, int col) { return r.Cells[col].Value is bool && (bool)r.Cells[col].Value; }

        /// <summary>Writes the confirmed choice (only called after 确认授权 with "我已了解" ticked).</summary>
        public void Apply(DesktopOpsSettings ops)
        {
            _grid.EndEdit();
            var grants = new List<DesktopGrant>();
            for (int i = 0; i < _icons.Count; i++)
            {
                var r = _grid.Rows[i];
                bool move = Checked(r, 1), open = Checked(r, 2), auto = Checked(r, 3);
                if (!move && !open) continue;
                grants.Add(new DesktopGrant { Path = _icons[i].ParsingName, Name = _icons[i].Name, Move = move, Open = open, AutoOpen = open && auto });
            }
            ops.Grants = grants;
            ops.Consented = grants.Count > 0;
            ops.DeviceId = grants.Count > 0 ? _deviceId : null;
            ops.ConsentUtc = DateTime.UtcNow;
            ops.PushAutonomous = grants.Any(g => g.Move) && _auto.Checked;
            ops.OpenAutonomous = grants.Any(g => g.AutoOpen) && _auto.Checked;
        }
    }
}
