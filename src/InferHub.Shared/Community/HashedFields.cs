using System.Globalization;
using System.Text;

namespace InferHub.Shared.Community;

/// <summary>
/// What a hash or a signature of the community covers: a name, then each field as <c>|length:value</c> in UTF-8. Anyone can write
/// it down again in any language, and no two different lists of fields give the same bytes.
/// </summary>
internal readonly struct HashedFields(string name)
{
    private readonly StringBuilder text = new(name);

    public void Add(string value) => text.Append('|').Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);

    public void Add(long value) => Add(value.ToString(CultureInfo.InvariantCulture));

    public byte[] Bytes() => Encoding.UTF8.GetBytes(text.ToString());
}
