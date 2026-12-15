namespace SciFile.Core.Domain;

public enum RelationDropKind
{
    Ordinary,
    SourceToTarget,
    TargetToSource
}

public readonly record struct RelationEndpoint(long ObjectId, string Guid);
