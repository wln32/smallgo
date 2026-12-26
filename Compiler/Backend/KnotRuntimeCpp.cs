using System.Reflection;
using System.Text;

namespace Knot.Backend;

/// <summary>
/// The C++ runtime every generated program includes.
///
/// The header is a real source file - <c>Compiler/Backend/knot_rt.hpp</c> - so it can be read,
/// diffed and syntax highlighted like the code it is. It is embedded in the compiler because
/// <c>knot build</c> has to be able to write it next to the generated source on a machine where
/// nothing else is installed.
/// </summary>
internal static class KnotRuntimeCpp {
    /// <summary>The name the generated program includes and the file is written as.</summary>
    public const string FileName = "knot_rt.hpp";

    private const string ResourceName = "Knot.Backend.knot_rt.hpp";

    private static string? _source;

    public static string Source => _source ??= Read();

    private static string Read() {
        var assembly = typeof(KnotRuntimeCpp).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName);
        if (stream == null) {
            // a build that lost the EmbeddedResource item has to say so: writing an empty header
            // would only move the failure to g++ and make it unreadable
            throw new InvalidOperationException(
                $"the C++ runtime resource '{ResourceName}' is missing from this build of knot");
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
