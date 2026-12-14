namespace ModApi.Core.Services;

public interface IEcsCursor
{
    bool Next(out int entity);
    ServiceValue Copy(int column, string prefix) => throw new NotSupportedException("Component snapshots unavailable.");
    EcsBatch Batch() => throw new NotSupportedException("Batch queries unavailable.");
    FieldType Type(int column, string field);
    FieldValue Read(int column, string field);
    // Validate the value against the host field before mutating ECS.
    void Write(int column, string field, FieldValue value);
    void Remove(int entity, string component);
    void Add(int entity, string component, IReadOnlyDictionary<string, FieldValue> fields);
}
