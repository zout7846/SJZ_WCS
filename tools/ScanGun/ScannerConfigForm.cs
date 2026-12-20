using System.Drawing;
using System.IO.Ports;
using System.Windows.Forms;

namespace ScanGun;

/// <summary>扫码枪配置窗口：新增/删除扫码枪，绑定站群和串口参数。</summary>
internal sealed class ScannerConfigForm : Form
{
    private readonly List<ScannerConfig> _scanners;
    private readonly ListBox _list = new();
    private readonly TextBox _name = new();
    private readonly ComboBox _station = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _port = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly ComboBox _baud = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _parity = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _dataBits = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _stopBits = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _suffix = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _enabled = new() { Text = "启用该扫码枪" };
    private ScannerConfig? _editing;
    private bool _loading;

    public IReadOnlyList<ScannerConfig> Scanners => _scanners;

    public ScannerConfigForm(List<ScannerConfig> scanners)
    {
        _scanners = scanners;
        Text = "扫码枪配置";
        ClientSize = new Size(780, 470);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Microsoft YaHei", 9F);

        BuildUi();
        BindComboItems();
        RefreshList();
    }

    private void BuildUi()
    {
        _list.Location = new Point(12, 12);
        _list.Size = new Size(220, 380);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
        _list.IntegralHeight = false;
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_loading)
            {
                return;
            }

            SaveFields();
            _editing = _list.SelectedIndex >= 0 && _list.SelectedIndex < _scanners.Count
                ? _scanners[_list.SelectedIndex]
                : null;
            LoadFields();
        };

        GroupBox fieldsGroup = new()
        {
            Text = "扫码枪参数",
            Location = new Point(244, 12),
            Size = new Size(524, 380),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        AddLabel(fieldsGroup, "名称", 18, 33);
        _name.Location = new Point(100, 30);
        _name.Size = new Size(380, 25);

        AddLabel(fieldsGroup, "站群", 18, 69);
        _station.Location = new Point(100, 66);
        _station.Size = new Size(120, 25);

        AddLabel(fieldsGroup, "串口", 18, 105);
        _port.Location = new Point(100, 102);
        _port.Size = new Size(120, 25);
        Button refreshPortButton = new()
        {
            Text = "刷新",
            Location = new Point(228, 101),
            Size = new Size(60, 27)
        };
        refreshPortButton.Click += (_, _) => RefreshPorts();

        AddLabel(fieldsGroup, "波特率", 18, 141);
        _baud.Location = new Point(100, 138);
        _baud.Size = new Size(120, 25);

        AddLabel(fieldsGroup, "校验位", 18, 177);
        _parity.Location = new Point(100, 174);
        _parity.Size = new Size(120, 25);

        AddLabel(fieldsGroup, "数据位", 18, 213);
        _dataBits.Location = new Point(100, 210);
        _dataBits.Size = new Size(120, 25);

        AddLabel(fieldsGroup, "停止位", 18, 249);
        _stopBits.Location = new Point(100, 246);
        _stopBits.Size = new Size(120, 25);

        AddLabel(fieldsGroup, "拆包方式", 18, 285);
        _suffix.Location = new Point(100, 282);
        _suffix.Size = new Size(220, 25);

        _enabled.Location = new Point(100, 318);
        _enabled.Size = new Size(180, 25);

        fieldsGroup.Controls.Add(_name);
        fieldsGroup.Controls.Add(_station);
        fieldsGroup.Controls.Add(_port);
        fieldsGroup.Controls.Add(refreshPortButton);
        fieldsGroup.Controls.Add(_baud);
        fieldsGroup.Controls.Add(_parity);
        fieldsGroup.Controls.Add(_dataBits);
        fieldsGroup.Controls.Add(_stopBits);
        fieldsGroup.Controls.Add(_suffix);
        fieldsGroup.Controls.Add(_enabled);

        Button addButton = new()
        {
            Text = "新增",
            Location = new Point(12, 400),
            Size = new Size(90, 28)
        };
        addButton.Click += (_, _) => AddScanner();

        Button deleteButton = new()
        {
            Text = "删除",
            Location = new Point(110, 400),
            Size = new Size(90, 28)
        };
        deleteButton.Click += (_, _) => DeleteScanner();

        Button saveButton = new()
        {
            Text = "保存",
            Location = new Point(578, 400),
            Size = new Size(90, 28)
        };
        saveButton.Click += (_, _) => SaveAndClose();

        Button cancelButton = new()
        {
            Text = "取消",
            Location = new Point(676, 400),
            Size = new Size(90, 28)
        };
        cancelButton.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Label hint = new()
        {
            Text = "同一站群只能绑定一台扫码枪；同一串口只能被一台启用的扫码枪占用。",
            Location = new Point(12, 438),
            Size = new Size(754, 20),
            ForeColor = Color.DimGray
        };

        Controls.Add(_list);
        Controls.Add(fieldsGroup);
        Controls.Add(addButton);
        Controls.Add(deleteButton);
        Controls.Add(saveButton);
        Controls.Add(cancelButton);
        Controls.Add(hint);

        AcceptButton = saveButton;
        CancelButton = cancelButton;
    }

    private static void AddLabel(Control parent, string text, int x, int y)
    {
        parent.Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true
        });
    }

    private void BindComboItems()
    {
        for (int group = 61; group <= 67; group++)
        {
            _station.Items.Add(group);
        }

        _baud.Items.AddRange(new object[] { 9600, 19200, 38400, 57600, 115200 });
        _parity.Items.AddRange(new object[] { "None", "Even", "Odd" });
        _dataBits.Items.AddRange(new object[] { 8, 7 });
        _stopBits.Items.AddRange(new object[] { "One", "Two" });
        _suffix.Items.Add("回车/换行（Enter）");
        _suffix.Items.Add("无结束符（80ms 空闲）");
        RefreshPorts();
    }

    private void RefreshPorts()
    {
        string current = _port.Text;
        _port.Items.Clear();
        foreach (string port in SerialPort.GetPortNames().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            _port.Items.Add(port);
        }

        if (!string.IsNullOrWhiteSpace(current))
        {
            _port.Text = current;
        }
        else if (_port.Items.Count > 0)
        {
            _port.SelectedIndex = 0;
        }
    }

    private void RefreshList()
    {
        int previous = _list.SelectedIndex;
        _loading = true;
        _list.Items.Clear();
        foreach (ScannerConfig scanner in _scanners)
        {
            _list.Items.Add(DisplayName(scanner));
        }

        if (_scanners.Count > 0)
        {
            _list.SelectedIndex = previous >= 0 && previous < _scanners.Count ? previous : 0;
            _editing = _scanners[_list.SelectedIndex];
            LoadFields();
        }
        else
        {
            _editing = null;
            ClearFields();
        }

        _loading = false;
    }

    private static string DisplayName(ScannerConfig scanner)
    {
        return scanner.Name + "（" + scanner.StationGroup + " · " + scanner.PortName + "）";
    }

    private void LoadFields()
    {
        _loading = true;
        if (_editing == null)
        {
            ClearFields();
            _loading = false;
            return;
        }

        _name.Text = _editing.Name;
        SelectComboValue(_station, _editing.StationGroup);
        _port.Text = _editing.PortName;
        SelectComboValue(_baud, _editing.BaudRate);
        SelectComboValue(_parity, _editing.Parity);
        SelectComboValue(_dataBits, _editing.DataBits);
        SelectComboValue(_stopBits, _editing.StopBits);
        _suffix.SelectedIndex = _editing.Suffix == "Enter" ? 0 : 1;
        _enabled.Checked = _editing.Enabled;
        SetFieldsEnabled(true);
        _loading = false;
    }

    private static void SelectComboValue(ComboBox combo, object value)
    {
        for (int index = 0; index < combo.Items.Count; index++)
        {
            if (Equals(combo.Items[index], value))
            {
                combo.SelectedIndex = index;
                return;
            }
        }

        combo.SelectedIndex = -1;
    }

    private void SaveFields()
    {
        if (_loading || _editing == null)
        {
            return;
        }

        _editing.Name = _name.Text.Trim();
        _editing.StationGroup = _station.SelectedItem is int group ? group : 61;
        _editing.PortName = _port.Text.Trim();
        _editing.BaudRate = _baud.SelectedItem is int baud ? baud : 9600;
        _editing.Parity = _parity.SelectedItem as string ?? "None";
        _editing.DataBits = _dataBits.SelectedItem is int bits ? bits : 8;
        _editing.StopBits = _stopBits.SelectedItem as string ?? "One";
        _editing.Suffix = _suffix.SelectedIndex == 0 ? "Enter" : "None";
        _editing.Enabled = _enabled.Checked;

        int index = _list.SelectedIndex;
        if (index >= 0 && index < _list.Items.Count)
        {
            _loading = true;
            _list.Items[index] = DisplayName(_editing);
            _loading = false;
        }
    }

    private void ClearFields()
    {
        _name.Text = "";
        _station.SelectedIndex = -1;
        _port.Text = "";
        _baud.SelectedIndex = -1;
        _parity.SelectedIndex = -1;
        _dataBits.SelectedIndex = -1;
        _stopBits.SelectedIndex = -1;
        _suffix.SelectedIndex = -1;
        _enabled.Checked = false;
        SetFieldsEnabled(false);
    }

    private void SetFieldsEnabled(bool enabled)
    {
        _name.Enabled = enabled;
        _station.Enabled = enabled;
        _port.Enabled = enabled;
        _baud.Enabled = enabled;
        _parity.Enabled = enabled;
        _dataBits.Enabled = enabled;
        _stopBits.Enabled = enabled;
        _suffix.Enabled = enabled;
        _enabled.Enabled = enabled;
    }

    private void AddScanner()
    {
        SaveFields();
        int station = Enumerable.Range(61, 7)
            .FirstOrDefault(group => _scanners.All(x => x.StationGroup != group));
        if (station == 0)
        {
            station = 61;
        }

        string port = SerialPort.GetPortNames()
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(candidate => _scanners.All(x =>
                !string.Equals(x.PortName, candidate, StringComparison.OrdinalIgnoreCase))) ?? "";

        ScannerConfig scanner = new()
        {
            Name = "扫码枪" + (_scanners.Count + 1),
            StationGroup = station,
            PortName = port,
            Enabled = true
        };
        _scanners.Add(scanner);
        RefreshList();
        _list.SelectedIndex = _scanners.Count - 1;
    }

    private void DeleteScanner()
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _scanners.Count)
        {
            return;
        }

        int index = _list.SelectedIndex;
        _scanners.RemoveAt(index);
        _loading = true;
        _list.SelectedIndex = -1;
        _loading = false;
        RefreshList();
        if (_scanners.Count > 0)
        {
            _list.SelectedIndex = Math.Min(index, _scanners.Count - 1);
        }
    }

    private void SaveAndClose()
    {
        SaveFields();
        if (!ValidateScanners())
        {
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private bool ValidateScanners()
    {
        HashSet<int> groups = new();
        HashSet<string> ports = new(StringComparer.OrdinalIgnoreCase);
        foreach (ScannerConfig scanner in _scanners)
        {
            if (string.IsNullOrWhiteSpace(scanner.Name))
            {
                return Warn("扫码枪名称不能为空");
            }

            if (scanner.StationGroup is < 61 or > 67)
            {
                return Warn("站群必须在 61～67 之间");
            }

            if (!scanner.Enabled)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(scanner.PortName))
            {
                return Warn("启用的扫码枪必须选择串口");
            }

            if (!groups.Add(scanner.StationGroup))
            {
                return Warn("站群 " + scanner.StationGroup + " 已绑定多台扫码枪，请只保留一台");
            }

            if (!ports.Add(scanner.PortName))
            {
                return Warn("串口 " + scanner.PortName + " 被多台扫码枪占用，请调整");
            }
        }

        return true;
    }

    private bool Warn(string message)
    {
        MessageBox.Show(this, message, "配置无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }
}
