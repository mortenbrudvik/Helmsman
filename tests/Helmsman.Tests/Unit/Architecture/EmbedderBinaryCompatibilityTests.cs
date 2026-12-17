using System.Reflection;
using System.Text.Json.Nodes;
using Helmsman.Infrastructure;

namespace Helmsman.Tests.Unit.Architecture;

/// <summary>
/// An app built against an earlier release of Helmsman.Engine calls the constructors and Deconstruct methods of its public
/// types by their exact signatures, so a new parameter, even an optional one, breaks it at run time (MissingMethodException).
/// These signatures are pinned as the releases shipped them: a new member of a public record goes in its body as an init
/// property, and a new constructor parameter goes in an overload, as commit 8a6d954b did for AuditEntry.Via.
/// </summary>
public class EmbedderBinaryCompatibilityTests
{
    [Fact]
    public void ToolsetCatalog_KeepsTheConstructorOf440()
    {
        typeof(ToolsetCatalog).GetConstructor(
            [
                typeof(string), typeof(IReadOnlyList<Toolset>), typeof(string),
                typeof(IReadOnlyList<MovedTool>), typeof(IReadOnlyList<string>),
            ])
            .Should().NotBeNull();
    }

    [Fact]
    public void ToolsetInfo_KeepsTheConstructorAndDeconstructOf440()
    {
        Type[] fields =
        [
            typeof(IReadOnlyList<string>), typeof(IReadOnlyList<string>), typeof(string), typeof(bool), typeof(IReadOnlyList<string>),
            typeof(int), typeof(IReadOnlyList<string>), typeof(IReadOnlyList<string>), typeof(IReadOnlyList<string>),
        ];

        typeof(ToolsetInfo).GetConstructors().Should().ContainSingle()
            .Which.GetParameters().Select(p => p.ParameterType).Should().Equal(fields);
        Deconstruct(typeof(ToolsetInfo)).Should().Equal(fields);
    }

    [Fact]
    public void AuditEntry_KeepsTheConstructorAndDeconstructOf430()
    {
        Type[] fields =
        [
            typeof(DateTimeOffset), typeof(string), typeof(string), typeof(string), typeof(long), typeof(AuditTarget), typeof(AuditTarget),
            typeof(IReadOnlyList<AuditItem>), typeof(JsonObject), typeof(JsonObject), typeof(int), typeof(string), typeof(AuditTarget),
        ];

        typeof(AuditEntry).GetConstructors().Should().ContainSingle()
            .Which.GetParameters().Select(p => p.ParameterType).Should().Equal(fields);
        Deconstruct(typeof(AuditEntry)).Should().Equal(fields);
    }

    private static IEnumerable<Type> Deconstruct(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Should().ContainSingle(m => m.Name == "Deconstruct").Which
            .GetParameters().Select(p => p.ParameterType.GetElementType()!);
}
