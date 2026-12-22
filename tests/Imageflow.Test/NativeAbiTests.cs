using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Imageflow.Bindings;
using Xunit;

namespace Imageflow.Test;

public class NativeAbiTests
{
    [Fact]
    public void EveryImportMatchesTheCHeader()
    {
        Assert.Equal((3, 1), (NativeMethods.ABI_MAJOR, NativeMethods.ABI_MINOR));
        Assert.Equal(typeof(int), Enum.GetUnderlyingType(typeof(NativeMethods.Lifetime)));
        Assert.Equal(0, (int)NativeMethods.Lifetime.OutlivesFunctionCall);
        Assert.Equal(1, (int)NativeMethods.Lifetime.OutlivesContext);

        var prototypes = ReadPrototypes();
        var imports = typeof(NativeMethods).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Static))
            .Where(m => (m.Attributes & MethodAttributes.PinvokeImpl) != 0);
        foreach (var method in imports)
        {
            var import = method.GetCustomAttribute<DllImportAttribute>()!;
            if (method.DeclaringType != typeof(NativeMethods) && import.Value != "imageflow") continue;

            var name = import.EntryPoint!;
            Assert.Equal(typeof(NativeMethods), method.DeclaringType);
            Assert.Equal("imageflow", import.Value);
            Assert.True(import.CallingConvention == CallingConvention.Cdecl && import.PreserveSig,
                $"{name} must use Cdecl and preserve the native signature");
            Assert.True(prototypes.TryGetValue(name, out var prototype), $"Unknown or duplicate import {name}");
            prototypes.Remove(name);

            CheckType(name, prototype.ReturnType, method.ReturnParameter);
            var parameters = method.GetParameters();
            Assert.True(parameters.Length == prototype.Parameters.Length, $"{name} parameter count differs from header");
            for (var i = 0; i < parameters.Length; i++)
            {
                CheckType(name, prototype.Parameters[i], parameters[i]);
            }
        }
        Assert.Empty(prototypes.Keys);
    }

    // Parse only named prototypes from the embedded extract. Reject unsupported declarations.
    private static Dictionary<string, (string ReturnType, string[] Parameters)> ReadPrototypes()
    {
        using var reader = new StreamReader(typeof(NativeAbiTests).Assembly.GetManifestResourceStream("imageflow_abi_3_1.h")!);
        var header = Regex.Replace(reader.ReadToEnd(), @"//[^\n]*", "");
        var result = new Dictionary<string, (string, string[])>();
        foreach (var declaration in header.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(declaration)) continue;
            var match = Regex.Match(declaration.Trim(), @"^(.+?)\b(imageflow_\w+)\s*\(([^()]*)\)$");
            Assert.True(match.Success, $"Invalid ABI declaration {declaration}");
            var args = match.Groups[3].Value.Trim();
            result.Add(match.Groups[2].Value, (match.Groups[1].Value.Trim(), args == "void" ? [] :
                args.Split(',').Select(p => Regex.Replace(p.Trim(), @"\b\w+$", "").Trim()).ToArray()));
        }
        return result;
    }

    private static void CheckType(string name, string native, ParameterInfo parameter)
    {
        // Creation and destruction exchange raw pointers. All other calls borrow SafeHandles.
        var expected = native switch
        {
            "void" => typeof(void),
            "bool" => typeof(bool),
            "uint32_t" => typeof(uint),
            "int32_t" => typeof(int),
            "size_t" => typeof(UIntPtr),
            "size_t *" => typeof(UIntPtr).MakeByRefType(),
            "int64_t *" => typeof(long).MakeByRefType(),
            "const uint8_t **" => typeof(IntPtr).MakeByRefType(),
            "enum imageflow_lifetime" => typeof(NativeMethods.Lifetime),
            "struct imageflow_context *" when parameter.Position >= 0 && name != "imageflow_context_destroy"
                => typeof(JobContextHandle),
            "const struct imageflow_json_response *" when parameter.Position >= 0 => typeof(JsonResponseHandle),
            "struct imageflow_context *" or "const struct imageflow_json_response *" or "struct imageflow_json_response *"
                or "void *" or "char *" or "const char *" or "const uint8_t *" => typeof(IntPtr),
            _ => throw new InvalidDataException($"Unsupported ABI type {native} in {name}")
        };
        var slot = $"{name} {parameter.Name ?? "return"} ({native})";
        Assert.True(parameter.ParameterType == expected && parameter.IsOut == expected.IsByRef && !parameter.IsIn,
            $"{slot} requires {(expected.IsByRef ? "out " : "")}{expected}, found {parameter}");
        var marshal = parameter.GetCustomAttribute<MarshalAsAttribute>();
        Assert.True(expected == typeof(bool) ? marshal?.Value == UnmanagedType.I1 : marshal == null,
            $"{slot} must use MarshalAs(I1) for bool only");
    }
}
