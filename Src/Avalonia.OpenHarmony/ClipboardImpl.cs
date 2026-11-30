// The system clipboard, through the app's ArkTS side. @ohos.pasteboard has no native API an app can call for
// itself, so ArkTS registers two functions with the N-API module before the app starts: setClipboardWriter
// (takes a function that puts a string on the clipboard, or clears it for undefined) and setClipboardReader
// (takes a function that starts a read, which comes back through setClipboardText). Until then the clipboard is
// simply not there: nothing is written, and a read finds nothing.
//
// Text only, which is what Filee puts there and reads from it.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Avalonia.Input;
using Avalonia.Input.Platform;

using OpenHarmony.NDK.Bindings.Native;

namespace Avalonia.OpenHarmony;

public sealed class ClipboardImpl : IClipboard
{
    /// <summary>How long a read waits for the ArkTS side before it reports an empty clipboard.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

    private static ArkCallback? _writer;
    private static ArkCallback? _reader;
    private static TaskCompletionSource<string?>? _pendingRead;

    public Task SetDataAsync(IAsyncDataTransfer? data)
    {
        return SetTextAsync(data is null ? Task.FromResult<string?>(null) : data.TryGetTextAsync());
    }

    public Task ClearAsync() => SetTextAsync(Task.FromResult<string?>(null));

    /// <summary>Nothing is held back until a flush, unlike on macOS: nothing to do.</summary>
    public Task FlushAsync() => Task.CompletedTask;

    public Task<IAsyncDataTransfer?> TryGetDataAsync() => ReadAsync();

    public Task<IAsyncDataTransfer?> TryGetInProcessDataAsync() => ReadAsync();

    private static async Task SetTextAsync(Task<string?> text)
    {
        var writer = _writer;
        if (writer is null)
            return;

        writer.Invoke(await text.ConfigureAwait(false));
    }

    private static async Task<IAsyncDataTransfer?> ReadAsync()
    {
        var reader = _reader;
        if (reader is null)
            return null;

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRead = completion;
        try
        {
            reader.Invoke();
            var finished = await Task.WhenAny(completion.Task, Task.Delay(ReadTimeout)).ConfigureAwait(false);
            if (finished != completion.Task)
                return null;

            var text = await completion.Task.ConfigureAwait(false);
            if (text is null)
                return null;

            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(text));
            return data;
        }
        finally
        {
            _pendingRead = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)], EntryPoint = "setClipboardWriter")]
    public static napi_value SetClipboardWriter(napi_env env, napi_callback_info info)
    {
        try
        {
            _writer = ArkCallback.FromFirstArgument(env, info);
        }
        catch (Exception e)
        {
            OHDebugHelper.Error(nameof(SetClipboardWriter), e);
        }

        return default;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)], EntryPoint = "setClipboardReader")]
    public static napi_value SetClipboardReader(napi_env env, napi_callback_info info)
    {
        try
        {
            _reader = ArkCallback.FromFirstArgument(env, info);
        }
        catch (Exception e)
        {
            OHDebugHelper.Error(nameof(SetClipboardReader), e);
        }

        return default;
    }

    /// <summary>The answer to a read: the text, or undefined/null for nothing (also when the read failed).</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)], EntryPoint = "setClipboardText")]
    public static napi_value SetClipboardText(napi_env env, napi_callback_info info)
    {
        try
        {
            _pendingRead?.TrySetResult(ArkCallback.StringArgument(env, info));
        }
        catch (Exception e)
        {
            OHDebugHelper.Error(nameof(SetClipboardText), e);
            _pendingRead?.TrySetResult(null);
        }

        return default;
    }
}

