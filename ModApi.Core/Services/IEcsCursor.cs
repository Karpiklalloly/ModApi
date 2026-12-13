namespace ModApi.Core.Services;

public interface IEcsCursor
{
    bool Next(out int entity);
    FieldType Type(int column, string field);
    FieldValue Read(int column, string field);
    void Write(int column, string field, FieldValue value);
    void Remove(int entity, string component);
    void Add(int entity, string component, IReadOnlyDictionary<string, FieldValue> fields);
}
