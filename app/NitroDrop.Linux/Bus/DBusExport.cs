// NitroDrop.Linux: a small object exporter over Tmds.DBus.Protocol (methods by name, introspection, Properties.GetAll).
// Copyright (c) 2026 Nitrobyte.

using System.Text;
using Tmds.DBus.Protocol;

namespace NitroDrop.Linux.Bus;

/// <summary>Thrown by a method body to answer with a D-Bus error (name + Turkish message for the caller).</summary>
public sealed class DBusMethodException(string name, string message) : Exception(message)
{
    public string ErrorName { get; } = name;
}

/// <summary>Reply builder handed to a method body.</summary>
public delegate void ReplyWriter(ref MessageWriter writer);

/// <summary>
/// One exported object: interface XML + a method table. Method bodies read their arguments from the request and
/// return a reply (signature + writer) or null for an empty reply. Exceptions become D-Bus errors.
/// </summary>
public sealed class DBusExport : IPathMethodHandler
{
    public delegate (string Signature, ReplyWriter Write)? Method(Message request);
    public delegate Task<(string Signature, ReplyWriter Write)?> AsyncMethod(Message request);

    private readonly Dictionary<(string Iface, string Member), AsyncMethod> _methods = new();
    private readonly List<ReadOnlyMemory<byte>> _xml = [];
    private readonly Dictionary<string, Func<Dictionary<string, VariantValue>>> _properties = new();
    private readonly Action<string>? _log;

    public DBusExport(string path, Action<string>? log = null)
    {
        Path = path;
        _log = log;
    }

    public string Path { get; }
    public bool HandlesChildPaths => false;

    /// <summary>Adds an interface's introspection fragment ("&lt;interface name=...&gt;...&lt;/interface&gt;").</summary>
    public DBusExport Interface(string xml)
    {
        _xml.Add(Encoding.UTF8.GetBytes(xml));
        return this;
    }

    public DBusExport On(string iface, string member, Method body)
    {
        _methods[(iface, member)] = req => Task.FromResult(body(req));
        return this;
    }

    public DBusExport OnAsync(string iface, string member, AsyncMethod body)
    {
        _methods[(iface, member)] = body;
        return this;
    }

    /// <summary>Answers org.freedesktop.DBus.Properties.GetAll/Get for <paramref name="iface"/> (BlueZ reads adverts this way).</summary>
    public DBusExport Properties(string iface, Func<Dictionary<string, VariantValue>> all)
    {
        _properties[iface] = all;
        return this;
    }

    public async ValueTask HandleMethodAsync(MethodContext context)
    {
        var req = context.Request;
        if (context.IsDBusIntrospectRequest)
        {
            context.ReplyIntrospectXml(_xml.ToArray(), Array.Empty<string>());
            return;
        }
        string iface = req.InterfaceAsString ?? "";
        string member = req.MemberAsString ?? "";
        try
        {
            if (iface == "org.freedesktop.DBus.Properties" && (member is "GetAll" or "Get"))
            {
                var reader = req.GetBodyReader();
                var name = reader.ReadString();
                if (!_properties.TryGetValue(name, out var all)) throw new DBusMethodException("org.freedesktop.DBus.Error.UnknownInterface", name);
                var dict = all();
                if (member == "GetAll")
                {
                    using var w = context.CreateReplyWriter("a{sv}");
                    w.WriteDictionary(dict);
                    context.Reply(w.CreateMessage());
                }
                else
                {
                    var prop = reader.ReadString();
                    if (!dict.TryGetValue(prop, out var v)) throw new DBusMethodException("org.freedesktop.DBus.Error.UnknownProperty", prop);
                    using var w = context.CreateReplyWriter("v");
                    w.WriteVariant(v);
                    context.Reply(w.CreateMessage());
                }
                return;
            }
            AsyncMethod? body = null;
            if (iface.Length > 0) _methods.TryGetValue((iface, member), out body);
            else if (_methods.Keys.Where(k => k.Member == member).ToList() is [var only]) body = _methods[only];
            if (body == null)
            {
                context.ReplyUnknownMethodError();
                return;
            }
            var result = await body(req).ConfigureAwait(false);
            if (context.NoReplyExpected) return;
            if (result is { } r)
            {
                // One writer, never a copy: it is a struct, and disposing a copy after CreateMessage gave the buffer of a
                // reply still waiting to be sent back to the pool ("Cannot advance before acquiring memory").
                var w = context.CreateReplyWriter(r.Signature);
                try
                {
                    r.Write(ref w);
                    context.Reply(w.CreateMessage());
                }
                finally { w.Dispose(); }
            }
            else
            {
                using var w = context.CreateReplyWriter(null!);
                context.Reply(w.CreateMessage());
            }
        }
        catch (DBusMethodException e)
        {
            if (!context.NoReplyExpected) context.ReplyError(e.ErrorName, e.Message);
        }
        catch (Exception e) when (e is DBusReadException or DBusUnexpectedValueException or IndexOutOfRangeException or InvalidOperationException or ArgumentException)
        {
            _log?.Invoke($"D-Bus {iface}.{member}: {e.Message}");
            if (!context.NoReplyExpected) context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", e.Message);
        }
        catch (Exception e)
        {
            _log?.Invoke($"D-Bus {iface}.{member} failed: {e}");
            if (!context.NoReplyExpected) context.ReplyError("org.freedesktop.DBus.Error.Failed", e.Message);
        }
    }
}

/// <summary>Writing helpers for the a{sv} / aa{sv} shapes the API uses.</summary>
public static class DBusWrite
{
    public static void Maps(ref MessageWriter w, IEnumerable<Dictionary<string, VariantValue>> maps)
    {
        var start = w.WriteArrayStart(DBusType.Array);
        foreach (var m in maps) w.WriteDictionary(m);
        w.WriteArrayEnd(start);
    }

    public static VariantValue Strings(IEnumerable<string> s) => VariantValue.Array(s.ToArray());

    public static VariantValue StringMap(IReadOnlyDictionary<string, string> d)
    {
        var dict = new Dict<string, string>();
        foreach (var (k, v) in d) dict.Add(k, v);
        return dict;
    }
}
