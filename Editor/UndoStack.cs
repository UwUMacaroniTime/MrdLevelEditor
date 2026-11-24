namespace MrdLevelEditor.Editor;

public sealed class UndoStack
{
    sealed record Op(string Name, Action Undo, Action Redo);
    readonly List<Op> undo = new(), redo = new();
    public event Action? Changed;
    public bool Dirty { get; set; }

    public void Push(string name, Action undoAction, Action redoAction)
    {
        undo.Add(new Op(name, undoAction, redoAction));
        if (undo.Count > 500) undo.RemoveAt(0);
        redo.Clear();
        Dirty = true;
        Changed?.Invoke();
    }

    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public string? UndoName => undo.Count > 0 ? undo[^1].Name : null;
    public string? RedoName => redo.Count > 0 ? redo[^1].Name : null;

    public void Undo()
    {
        if (undo.Count == 0) return;
        var op = undo[^1]; undo.RemoveAt(undo.Count - 1);
        op.Undo(); redo.Add(op); Dirty = true; Changed?.Invoke();
    }

    public void Redo()
    {
        if (redo.Count == 0) return;
        var op = redo[^1]; redo.RemoveAt(redo.Count - 1);
        op.Redo(); undo.Add(op); Dirty = true; Changed?.Invoke();
    }

    public void Clear() { undo.Clear(); redo.Clear(); Dirty = false; Changed?.Invoke(); }
}
