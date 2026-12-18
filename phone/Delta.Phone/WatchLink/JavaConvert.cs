using Android.Runtime;

namespace Delta.Phone.WatchLink;

/// <summary>
/// Converts between .NET values and the Java objects the Connect IQ Mobile SDK
/// accepts/returns (String, Integer/Long, Float/Double, Boolean, List, Map).
/// </summary>
public static class JavaConvert
{
    public static Java.Lang.Object? ToJava(object? value) => value switch
    {
        null => null,
        Java.Lang.Object j => j,
        string s => new Java.Lang.String(s),
        bool b => Java.Lang.Boolean.ValueOf(b),
        int i => Java.Lang.Integer.ValueOf(i),
        long l => Java.Lang.Long.ValueOf(l),
        float f => Java.Lang.Float.ValueOf(f),
        double d => Java.Lang.Double.ValueOf(d),
        IDictionary<string, object?> dict => ToJavaMap(dict),
        System.Collections.IEnumerable list => ToJavaList(list),
        _ => new Java.Lang.String(value.ToString() ?? string.Empty),
    };

    private static Java.Util.HashMap ToJavaMap(IDictionary<string, object?> dict)
    {
        var map = new Java.Util.HashMap();
        foreach (var (key, val) in dict)
        {
            map.Put(new Java.Lang.String(key), ToJava(val));
        }
        return map;
    }

    private static Java.Util.ArrayList ToJavaList(System.Collections.IEnumerable items)
    {
        var list = new Java.Util.ArrayList();
        foreach (var item in items)
        {
            list.Add(ToJava(item));
        }
        return list;
    }

    public static object? FromJava(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string or bool or int or long or float or double:
                return value switch { int n => (long)n, float x => (double)x, _ => value };
            case Java.Lang.String s:
                return s.ToString();
            case Java.Lang.Boolean b:
                return b.BooleanValue();
            case Java.Lang.Integer i:
                return (long)i.IntValue();
            case Java.Lang.Long l:
                return l.LongValue();
            case Java.Lang.Float f:
                return (double)f.FloatValue();
            case Java.Lang.Double d:
                return d.DoubleValue();
        }

        if (value is not Java.Lang.Object jobj)
        {
            return value.ToString();
        }

        if (IsInstance(jobj, "java/util/Map"))
        {
            // JavaDictionary wraps a java.util.Map as a .NET IDictionary.
            var map = new JavaDictionary(jobj.Handle, JniHandleOwnership.DoNotTransfer);
            var result = new Dictionary<string, object?>();
            foreach (System.Collections.DictionaryEntry entry in map)
            {
                result[entry.Key?.ToString() ?? string.Empty] = FromJava(entry.Value);
            }
            return result;
        }

        if (IsInstance(jobj, "java/util/List"))
        {
            var list = new JavaList(jobj.Handle, JniHandleOwnership.DoNotTransfer);
            var result = new List<object?>();
            foreach (var item in list)
            {
                result.Add(FromJava(item));
            }
            return result;
        }

        return jobj.ToString();
    }

    private static bool IsInstance(Java.Lang.Object value, string jniClassName)
    {
        var cls = JNIEnv.FindClass(jniClassName);
        try
        {
            return JNIEnv.IsInstanceOf(value.Handle, cls);
        }
        finally
        {
            JNIEnv.DeleteGlobalRef(cls);
        }
    }
}
