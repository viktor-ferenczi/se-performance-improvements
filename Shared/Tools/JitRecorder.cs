#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Reflection;

namespace Shared.Tools;

// Records the methods the runtime compiles for the first time while it is enabled, from the
// runtime's own JIT events, in process. .NET only: on .NET Framework the runtime events go to
// ETW alone and an EventListener never sees them.
//
// Only first compiles count: tier 0, minimally optimized, or fully optimized for the methods
// the runtime does not tier. Tier-1, instrumented and OSR compiles are later versions of a
// method which already ran. Dynamic methods (protobuf serializers, Harmony patches) and
// generic methods are skipped, they can't be found again by metadata token.
public sealed class JitRecorder : EventListener
{
    private const string RuntimeSource = "Microsoft-Windows-DotNETRuntime";
    private const long JitKeyword = 0x10;
    private const int MethodLoadVerbose = 143;

    private const uint DynamicFlag = 0x1;
    private const uint GenericFlag = 0x2;
    private const int TierShift = 7;
    private const uint TierMask = 0xf;
    private const uint TierMinOptJitted = 1;
    private const uint TierOptimized = 2;
    private const uint TierQuickJitted = 3;

    // Initialized before the base constructor, which already calls OnEventSourceCreated
    private readonly object sync = new object();
    private readonly MethodList recorded = new MethodList();
    private int methodIdIndex = -1;
    private int flagsIndex = -1;

    public int Count
    {
        get
        {
            lock (sync)
                return recorded.Count;
        }
    }

    // Moves the methods recorded so far into the list given, and starts over
    public void DrainInto(MethodList list)
    {
        lock (sync)
        {
            list.AddRange(recorded);
            recorded.Clear();
        }
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == RuntimeSource)
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)JitKeyword);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventId != MethodLoadVerbose || e.Payload == null)
            return;

        try
        {
            if (methodIdIndex < 0)
            {
                methodIdIndex = e.PayloadNames.IndexOf("MethodID");
                flagsIndex = e.PayloadNames.IndexOf("MethodFlags");
                if (methodIdIndex < 0 || flagsIndex < 0)
                    return;
            }

            var flags = Convert.ToUInt32(e.Payload[flagsIndex]);
            if ((flags & (DynamicFlag | GenericFlag)) != 0)
                return;

            var tier = (flags >> TierShift) & TierMask;
            if (tier != TierQuickJitted && tier != TierMinOptJitted && tier != TierOptimized)
                return;

            var methodId = Convert.ToUInt64(e.Payload[methodIdIndex]);
            var method = MethodBase.GetMethodFromHandle(
                RuntimeMethodHandle.FromIntPtr((IntPtr)(long)methodId)
            );
            if (method == null || method.DeclaringType?.IsGenericType == true)
                return;

            var module = method.Module;
            if (module.Assembly.IsDynamic)
                return;

            var methodRef = new MethodRef(module.ModuleVersionId, method.MetadataToken);
            lock (sync)
            {
                if (!recorded.Contains(methodRef))
                    recorded.Add(
                        methodRef,
                        module.Assembly.GetName().Name,
                        $"{method.DeclaringType?.FullName}::{method.Name}"
                    );
            }
        }
        catch (Exception)
        {
            // A method the reflection API can't describe; it stays out of the list
        }
    }
}
#endif
