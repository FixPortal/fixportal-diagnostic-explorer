using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;

namespace DiagnosticExplorer.UnitTests;

/// <summary>
///     The five packed libraries are consumed from NuGet, so their public surface is a contract:
///     a removed or retyped member is a breaking change that a green build says nothing about.
///     Each library's exported types and their public and protected members are compared with the
///     approved snapshot in <c>PublicSurface/</c>. When the surface is changed on purpose, run the
///     suite with <c>DIAG_UPDATE_PUBLIC_SURFACE=1</c> and commit the rewritten snapshot, which
///     puts the API change in the diff a reviewer reads (F10).
/// </summary>
public sealed class PublicSurfaceTests
{
    public static TheoryData<string> Libraries =>
        [
            "DiagnosticExplorer",
            "DiagnosticExplorer.Hosting",
            "DiagnosticExplorer.Extensions.Logging",
            "DiagnosticExplorer.NLog",
            "DiagnosticExplorer.Serilog",
        ];

    [Theory]
    [MemberData(nameof(Libraries))]
    public void ThePublicSurface_MatchesTheApprovedSnapshot(string library)
    {
        string actual = Describe(LoadLibrary(library));
        string approvedPath = Path.Combine(AppContext.BaseDirectory, "PublicSurface", library + ".txt");

        if (Environment.GetEnvironmentVariable("DIAG_UPDATE_PUBLIC_SURFACE") == "1")
        {
            File.WriteAllText(SourceSnapshotPath(library), actual);
            return;
        }

        File.Exists(approvedPath).Should().BeTrue("every packed library has an approved snapshot");
        string approved = File.ReadAllText(approvedPath).Replace("\r\n", "\n");

        actual
            .Should()
            .Be(
                approved,
                "the public surface of {0} changed; if that is intended, rerun with DIAG_UPDATE_PUBLIC_SURFACE=1 and commit PublicSurface/{0}.txt",
                library
            );
    }

    private static Assembly LoadLibrary(string library) =>
        library switch
        {
            "DiagnosticExplorer" => typeof(DiagnosticManager).Assembly,
            "DiagnosticExplorer.Hosting" => typeof(RegistrationHandler).Assembly,
            _ => Assembly.Load(library),
        };

    private static string Describe(Assembly assembly)
    {
        StringBuilder text = new();
        foreach (
            Type type in assembly.GetExportedTypes().OrderBy(candidate => candidate.FullName, StringComparer.Ordinal)
        )
        {
            text.Append(KindOf(type)).Append(' ').Append(type.FullName);
            if (
                type.BaseType is { } baseType
                && baseType != typeof(object)
                && baseType != typeof(ValueType)
                && baseType != typeof(Enum)
            )
            {
                text.Append(" : ").Append(baseType.FullName);
            }

            foreach (
                Type contract in type.GetInterfaces().OrderBy(candidate => candidate.FullName, StringComparer.Ordinal)
            )
            {
                text.Append(" + ").Append(contract.FullName);
            }

            text.Append('\n');

            const BindingFlags all =
                BindingFlags.Public
                | BindingFlags.NonPublic
                | BindingFlags.Instance
                | BindingFlags.Static
                | BindingFlags.DeclaredOnly;
            foreach (
                string member in type.GetMembers(all)
                    .Where(IsExposed)
                    .Select(candidate => $"  {candidate.MemberType} {candidate}")
                    .Order(StringComparer.Ordinal)
            )
            {
                text.Append(member).Append('\n');
            }
        }

        return text.ToString();
    }

    private static string KindOf(Type type) =>
        type switch
        {
            { IsEnum: true } => "enum",
            { IsInterface: true } => "interface",
            { IsValueType: true } => "struct",
            { IsAbstract: true, IsSealed: true } => "static class",
            { IsAbstract: true } => "abstract class",
            { IsSealed: true } => "sealed class",
            _ => "class",
        };

    private static bool IsExposed(MemberInfo member) =>
        member switch
        {
            MethodBase method => (method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly)
                && !method.IsDefined(typeof(CompilerGeneratedAttribute), false),
            FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
            PropertyInfo property => property.GetMethod is { } getter
                ? getter.IsPublic || getter.IsFamily || getter.IsFamilyOrAssembly
                : property.SetMethod is { IsPublic: true } or { IsFamily: true },
            EventInfo events => events.AddMethod is { IsPublic: true } or { IsFamily: true },
            Type nested => nested.IsNestedPublic || nested.IsNestedFamily,
            _ => false,
        };

    private static string SourceSnapshotPath(string library, [CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "PublicSurface", library + ".txt");
}
