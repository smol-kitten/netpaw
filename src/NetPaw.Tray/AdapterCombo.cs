namespace NetPaw.Tray;

/// <summary>An adapter list whose first item means "none" and that keeps a stored adapter which is not present now (an unplugged dock):
/// it is shown as its own item, so saving the form does not drop the binding.</summary>
static class AdapterCombo
{
    sealed record Absent(string Name) { public override string ToString() => Name + "  (not present)"; }

    /// <summary>Selects the adapter by name; null selects the first item. An absent adapter gets an item; the one of an earlier call goes.</summary>
    public static void Select(ComboBox box, string? name)
    {
        foreach (var old in box.Items.OfType<Absent>().ToList()) box.Items.Remove(old);
        if (name is null) { box.SelectedIndex = 0; return; }
        var i = box.Items.IndexOf(name);
        box.SelectedIndex = i > 0 ? i : box.Items.Add(new Absent(name));
    }

    /// <summary>The selected adapter's stored name; null for the first item.</summary>
    public static string? Selected(ComboBox box) => box.SelectedIndex <= 0 ? null : box.SelectedItem is Absent a ? a.Name : (string)box.SelectedItem!;
}
