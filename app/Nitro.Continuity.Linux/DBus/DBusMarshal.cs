// Nitro.Continuity.Linux: D-Bus body readers/writers shared by the BlueZ and PipeWire clients.
// Copyright (c) 2026 Nitrobyte.

using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.DBus;

/// <summary>Readers for the container types BlueZ / PipeWire use (a{oa{sa{sv}}}, a{sa{sv}}, a{oa{sv}}) and small call helpers.</summary>
public static class DBusMarshal
{
    public sealed record PropertiesChange(string Path, string Interface, Dictionary<string, VariantValue> Changed, string[] Invalidated);
    public sealed record InterfacesAddedSignal(string Path, Dictionary<string, Dictionary<string, VariantValue>> Interfaces);
    public sealed record InterfacesRemovedSignal(string Path, string[] Interfaces);

    /// <summary>ObjectManager.GetManagedObjects reply: a{oa{sa{sv}}}.</summary>
    public static Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> ReadManagedObjects(Message m, object? _)
    {
        var r = m.GetBodyReader();
        var result = new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>(StringComparer.Ordinal);
        var end = r.ReadArrayStart(DBusType.DictEntry);
        while (r.HasNext(end))
        {
            r.AlignStruct();
            var path = r.ReadObjectPathAsString();
            result[path] = ReadInterfaces(ref r);
        }
        return result;
    }

    /// <summary>a{sa{sv}} (interface → properties).</summary>
    public static Dictionary<string, Dictionary<string, VariantValue>> ReadInterfaces(ref Reader r)
    {
        var d = new Dictionary<string, Dictionary<string, VariantValue>>(StringComparer.Ordinal);
        var end = r.ReadArrayStart(DBusType.DictEntry);
        while (r.HasNext(end))
        {
            r.AlignStruct();
            var name = r.ReadString();
            d[name] = r.ReadDictionaryOfStringToVariantValue();
        }
        return d;
    }

    /// <summary>a{oa{sv}} (object → properties), e.g. org.ofono GetModems / GetCalls.</summary>
    public static Dictionary<string, Dictionary<string, VariantValue>> ReadObjectProperties(Message m, object? _)
    {
        var r = m.GetBodyReader();
        var d = new Dictionary<string, Dictionary<string, VariantValue>>(StringComparer.Ordinal);
        var end = r.ReadArrayStart(DBusType.DictEntry);
        while (r.HasNext(end))
        {
            r.AlignStruct();
            var path = r.ReadObjectPathAsString();
            d[path] = r.ReadDictionaryOfStringToVariantValue();
        }
        return d;
    }

    public static PropertiesChange ReadPropertiesChanged(Message m, object? _)
    {
        var path = m.PathAsString ?? "";
        var r = m.GetBodyReader();
        var iface = r.ReadString();
        var changed = r.ReadDictionaryOfStringToVariantValue();
        var invalidated = r.ReadArrayOfString();
        return new(path, iface, changed, invalidated);
    }

    public static InterfacesAddedSignal ReadInterfacesAdded(Message m, object? _)
    {
        var r = m.GetBodyReader();
        var path = r.ReadObjectPathAsString();
        return new(path, ReadInterfaces(ref r));
    }

    public static InterfacesRemovedSignal ReadInterfacesRemoved(Message m, object? _)
    {
        var r = m.GetBodyReader();
        var path = r.ReadObjectPathAsString();
        return new(path, r.ReadArrayOfString());
    }

    public static byte[] ReadByteArray(Message m, object? _) => m.GetBodyReader().ReadArrayOfByte();
    public static string ReadObjectPathReply(Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString();
    public static VariantValue ReadVariantReply(Message m, object? _) => m.GetBodyReader().ReadVariantValue();
    public static Dictionary<string, VariantValue> ReadPropertiesReply(Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue();

    /// <summary>Calls a method with no arguments and no reply value.</summary>
    public static Task CallAsync(DBusConnection c, string dest, string path, string iface, string member)
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, iface, member, null, MessageFlags.None);
        return c.CallMethodAsync(w.CreateMessage());
    }

    /// <summary>Calls a method taking one string ("s").</summary>
    public static Task CallAsync(DBusConnection c, string dest, string path, string iface, string member, string arg)
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, iface, member, "s", MessageFlags.None);
        w.WriteString(arg);
        return c.CallMethodAsync(w.CreateMessage());
    }

    /// <summary>Calls a method taking one object path ("o").</summary>
    public static Task CallWithPathAsync(DBusConnection c, string dest, string path, string iface, string member, string objectPath)
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, iface, member, "o", MessageFlags.None);
        w.WriteObjectPath(objectPath);
        return c.CallMethodAsync(w.CreateMessage());
    }

    /// <summary>org.freedesktop.DBus.Properties.Set(s iface, s name, v value).</summary>
    public static Task SetPropertyAsync(DBusConnection c, string dest, string path, string iface, string name, VariantValue value)
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, "org.freedesktop.DBus.Properties", "Set", "ssv", MessageFlags.None);
        w.WriteString(iface);
        w.WriteString(name);
        w.WriteVariant(value);
        return c.CallMethodAsync(w.CreateMessage());
    }

    public static Task<Dictionary<string, VariantValue>> GetAllPropertiesAsync(DBusConnection c, string dest, string path, string iface)
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, "org.freedesktop.DBus.Properties", "GetAll", "s", MessageFlags.None);
        w.WriteString(iface);
        return c.CallMethodAsync(w.CreateMessage(), ReadPropertiesReply, null);
    }

    public static Task<Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>> GetManagedObjectsAsync(DBusConnection c, string dest, string path = "/")
    {
        using var w = c.GetMessageWriter();
        w.WriteMethodCallHeader(dest, path, "org.freedesktop.DBus.ObjectManager", "GetManagedObjects", null, MessageFlags.None);
        return c.CallMethodAsync(w.CreateMessage(), ReadManagedObjects, null);
    }

    /// <summary>The D-Bus error name of a failed call (e.g. "org.bluez.Error.NotPermitted"), or null for other exceptions.</summary>
    public static string? ErrorName(Exception e) => (e as DBusErrorReplyException)?.ErrorName;
}
