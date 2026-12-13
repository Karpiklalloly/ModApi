namespace ModApi.Core.Services;

public interface IEcsCall
{
    IEcsCursor Open(string name);
    IEcsCursor Events(string component);
    void Emit(string component, IReadOnlyDictionary<string, FieldValue> fields);
}