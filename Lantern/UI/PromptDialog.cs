using Lantern.UI;

namespace Lantern.UI;

/// <summary>Small modal for one line of user input, styled like the rest of Lantern.</summary>
internal sealed class PromptDialog : Form
{
    private readonly TextBox _input = new() { Dock = DockStyle.Fill, MaxLength = 128, AccessibleName = "Value" };

    public PromptDialog(string title, string message, string initial)
    {
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = title;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(480, 190);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        var layout = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Auto(), Ui.Auto());
        var prompt = Ui.Label(message);
        prompt.MaximumSize = new Size(430, 0);
        layout.Controls.Add(prompt, 0, 0);
        _input.Text = initial;
        _input.SelectAll();
        layout.Controls.Add(_input, 0, 1);
        var accept = Ui.Button("OK", (_, _) => { DialogResult = DialogResult.OK; Close(); }, true);
        var cancel = Ui.Button("Cancel", (_, _) => { DialogResult = DialogResult.Cancel; Close(); });
        layout.Controls.Add(Ui.Toolbar(accept, cancel), 0, 2);
        Controls.Add(layout);
        AcceptButton = accept;
        CancelButton = cancel;
    }

    public string Value => _input.Text.Trim();
}
