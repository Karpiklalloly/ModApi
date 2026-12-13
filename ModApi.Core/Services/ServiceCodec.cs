namespace ModApi.Core.Services;

public static class ServiceCodec
{
    // Pass the ref struct explicitly: generated converters are static and never capture a call.
    public static TResult[] Map<T, TResult>(ServiceCall call, T[] items, Func<ServiceCall, T, TResult> convert)
    {
        if (items.Length > ServiceValue.MaxItems) throw new InvalidDataException("Array too large.");
        var result = new TResult[items.Length];
        for (int i = 0; i < items.Length; i++) result[i] = convert(call, items[i]);
        return result;
    }
}
