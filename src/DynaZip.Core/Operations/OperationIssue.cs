namespace DynaZip.Core.Operations;

/// <summary>A problem with one entry or file that did not stop the whole job.</summary>
public sealed record OperationIssue(string Name, string Message);
