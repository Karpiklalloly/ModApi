namespace ModApi.Core.Services;

// VM arrays are copies. Only the host's buffers may be reused between blocks.
public sealed class EcsBatch(Func<BatchField[]?> next, Action<double[][]> commit)
{
    private Func<double[]>[]? _pending;

    public BatchField[]? Next()
    {
        Finish();
        return next();
    }

    public void Stage(Func<double[]>[] readers) => _pending = readers;

    public void Finish()
    {
        if (_pending is not { } readers) return;
        _pending = null;
        commit(Array.ConvertAll(readers, read => read()));
    }
}

public readonly record struct BatchField(int Column, string Name, double[] Values);
