using System.Text.Json;
using System.Text.Json.Serialization;

namespace GearQueue.Serialization;

public class GearQueueJsonJobSerializer(JsonSerializerOptions options) : IGearQueueJobSerializer
{
    public GearQueueJsonJobSerializer() : this(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    })
    {
    }

    public T Deserialize<T>(ReadOnlySpan<byte> jobData)
    {
        return JsonSerializer.Deserialize<T>(jobData, options)!;
    }

    public byte[] Serialize<T>(T job)
    {
        // Straight to UTF-8, without an intermediate string
        return JsonSerializer.SerializeToUtf8Bytes(job, options);
    }
}