// Calling back into the app's ArkTS side. ArkTS hands a function to a N-API entry point; the managed side keeps a
// reference and calls it on the same thread (the ArkTS thread, which is also Avalonia's UI thread here).

using System.Runtime.InteropServices;
using System.Text;

using OpenHarmony.NDK.Bindings.Native;

namespace Avalonia.OpenHarmony;

public sealed unsafe class ArkCallback
{
    private readonly napi_env _env;
    private readonly napi_ref _reference;

    private ArkCallback(napi_env env, napi_ref reference)
    {
        _env = env;
        _reference = reference;
    }

    /// <summary>The function that is the first argument of the call <paramref name="info"/> describes, or null if there is none.</summary>
    public static ArkCallback? FromFirstArgument(napi_env env, napi_callback_info info)
    {
        ulong argc = 1;
        var args = stackalloc napi_value[1];
        if (node_api.napi_get_cb_info(env, info, &argc, args, null, null) != napi_status.napi_ok || argc < 1)
            return null;

        napi_valuetype type = default;
        if (node_api.napi_typeof(env, args[0], &type) != napi_status.napi_ok || type != napi_valuetype.napi_function)
            return null;

        napi_ref reference = default;
        if (node_api.napi_create_reference(env, args[0], 1, &reference) != napi_status.napi_ok)
            return null;

        return new ArkCallback(env, reference);
    }

    public static string? StringArgument(napi_env env, napi_callback_info info)
    {
        ulong argc = 1;
        var args = stackalloc napi_value[1];
        if (node_api.napi_get_cb_info(env, info, &argc, args, null, null) != napi_status.napi_ok || argc < 1)
            return null;

        return StringValue(env, args[0]);
    }

    /// <summary>A JS string as .NET's; null for undefined or null, empty for anything else that is not a string.</summary>
    public static string? StringValue(napi_env env, napi_value value)
    {
        napi_valuetype type = default;
        if (node_api.napi_typeof(env, value, &type) != napi_status.napi_ok)
            return null;
        if (type is napi_valuetype.napi_undefined or napi_valuetype.napi_null)
            return null;
        if (type != napi_valuetype.napi_string)
            return string.Empty;

        ulong length = 0;
        node_api.napi_get_value_string_utf8(env, value, null, 0, &length);
        var bytes = new byte[length + 1];
        fixed (byte* pointer = bytes)
        {
            if (node_api.napi_get_value_string_utf8(env, value, (sbyte*)pointer, (ulong)bytes.Length, &length) != napi_status.napi_ok)
                return null;
        }

        return Encoding.UTF8.GetString(bytes, 0, (int)length);
    }

    private static napi_value String(napi_env env, string? text)
    {
        napi_value value = default;
        if (text is null)
        {
            node_api.napi_get_undefined(env, &value);
            return value;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* pointer = bytes)
        {
            node_api.napi_create_string_utf8(env, (sbyte*)pointer, (ulong)bytes.Length, &value);
        }

        return value;
    }

    public void Invoke()
    {
        napi_value function = default, result = default;
        if (node_api.napi_get_reference_value(_env, _reference, &function) != napi_status.napi_ok)
            return;

        node_api.napi_call_function(_env, default, function, 0, null, &result);
    }

    /// <summary>Calls the function with one argument: a string, or undefined for null.</summary>
    public void Invoke(string? argument)
    {
        napi_value function = default, result = default;
        if (node_api.napi_get_reference_value(_env, _reference, &function) != napi_status.napi_ok)
            return;

        var argv = stackalloc napi_value[1];
        argv[0] = String(_env, argument);
        node_api.napi_call_function(_env, default, function, 1, argv, &result);
    }
}

