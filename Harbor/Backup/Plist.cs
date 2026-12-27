using Claunia.PropertyList;

namespace Harbor;

/// Property lists as plain .NET values.
public static class Plist
{
    public static object Parse(byte[] data) => PropertyListParser.Parse(data).ToObject();

    public static Dictionary<string, object> ParseDictionary(byte[] data) =>
        Parse(data) as Dictionary<string, object> ?? throw new HarborException(HarborError.Protocol, "plist");

    public static Dictionary<string, object> ReadDictionary(string path) => ParseDictionary(File.ReadAllBytes(path));

    public static byte[] Binary(object value) => BinaryPropertyListWriter.WriteToArray(NSObject.Wrap(value));

    public static byte[] Xml(object value) => System.Text.Encoding.UTF8.GetBytes(NSObject.Wrap(value).ToXmlPropertyList());

    public static T? Get<T>(this Dictionary<string, object> dictionary, string key) =>
        dictionary.TryGetValue(key, out var value) && value is T typed ? typed : default;

    public static long Int(this Dictionary<string, object> dictionary, string key) =>
        dictionary.GetValueOrDefault(key) switch { long l => l, int i => i, double d => (long)d, _ => 0 };
}
