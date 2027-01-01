// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>A declared table with its names as PostgreSQL stores them, so that a delivery finds a table or column whose name was cut.</summary>
internal sealed class PostgreSqlStoredTable(IDeliverableTable declared) : IDeliverableTable
{
    /// <summary>The table as its file has it.</summary>
    internal IDeliverableTable Declared => declared;

    public string Name { get; } = PostgreSqlStoredNames.OfIdentifier(declared.Name);
    public string Schema { get; } = PostgreSqlStoredNames.OfIdentifier(declared.Schema);

    public IReadOnlyList<DataDelivery> DataDeliveries { get; } = (declared.DataDeliveries ?? [])
        .Select(d => JsonConvert.DeserializeObject<DataDelivery>(PostgreSqlStoredNames.InModel(JsonConvert.SerializeObject(d), (_, _) => { }))).ToList();

    public IReadOnlyList<IDeliverableColumn> DeliverableColumns { get; } = (declared.DeliverableColumns ?? [])
        .Select(c => (IDeliverableColumn)new Column(PostgreSqlStoredNames.OfIdentifier(c.Name), c.Nullable, c.DataType, c.IsFilledByServer)).ToList();

    public IReadOnlyList<IDeliverableForeignKey> DeliverableForeignKeys { get; } = (declared.DeliverableForeignKeys ?? [])
        .Select(f => (IDeliverableForeignKey)new ForeignKey(PostgreSqlStoredNames.InList(f.Columns), PostgreSqlStoredNames.OfIdentifier(f.RelatedTable),
            PostgreSqlStoredNames.OfIdentifier(f.RelatedTableSchema))).ToList();

    private sealed record Column(string Name, bool Nullable, string DataType, bool IsFilledByServer) : IDeliverableColumn;

    private sealed record ForeignKey(string Columns, string RelatedTable, string RelatedTableSchema) : IDeliverableForeignKey;
}
