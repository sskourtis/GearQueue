using System.Globalization;
using System.Reflection;
using GearQueue.Options.Validation;

namespace GearQueue.Options.Parser;

/// <summary>
/// Parses GearQueue connection strings: <c>Hosts=host1:4730,host2; MaxConnections=10; ReceiveTimeout=00:00:30</c>.
/// <list type="bullet">
/// <item>Keys are case-insensitive. <c>Hosts</c> is required; every other key sets the property of the same name
/// on the options, on every host's options, or on every host's connection settings.</item>
/// <item>Values are parsed with the invariant culture (TimeSpan as <c>[d.]hh:mm:ss[.fff]</c>). A value that can't be
/// parsed throws, instead of silently keeping the default.</item>
/// <item>Keys that don't apply are ignored, so a single connection string can be shared by producers and workers.</item>
/// <item>IPv6 addresses must be written in brackets: <c>[::1]:4730</c>.</item>
/// </list>
/// </summary>
public static class ConnectionStringParser
{
    private const string HostsPropertyName = "Hosts";
    private const int DefaultPort = 4730;

    private const BindingFlags PropertyLookup = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;

    private static readonly string[] WorkerHostProperties = PropertyNames<WorkerHostsOptions>(except: nameof(WorkerHostsOptions.Host));

    private static readonly string[] ConnectionPoolProperties = PropertyNames<ConnectionPoolOptions>(except: nameof(ConnectionPoolOptions.Host));

    // Hostname and Port come from "Hosts" and are never set globally
    private static readonly string[] HostProperties = PropertyNames<HostOptions>(except: [nameof(HostOptions.Hostname), nameof(HostOptions.Port)]);

    private static string[] PropertyNames<T>(params string[] except) => typeof(T)
        .GetProperties()
        .Where(p => p.CanWrite && !except.Contains(p.Name))
        .Select(p => p.Name)
        .ToArray();

    /// <summary>
    /// Converts a GearQueue connection string to producer options
    /// </summary>
    /// <exception cref="FormatException">A value can't be parsed</exception>
    /// <exception cref="InvalidOperationException">The resulting options are invalid</exception>
    public static ProducerOptions ParseToProducerOptions(string connectionString)
    {
        var configOptions = GetConfiguration(connectionString);

        var options = new ProducerOptions();

        foreach (var option in configOptions)
        {
            if (IsKey(option.Name, HostsPropertyName))
            {
                options.ConnectionPools = ParseHosts(option.Value)
                    .Select(h => new ConnectionPoolOptions
                    {
                        Host = h
                    }).ToList();
            }
            else if (Contains(ConnectionPoolProperties, option.Name))
            {
                foreach (var pool in options.ConnectionPools)
                {
                    SetPropertyValue(pool, option.Name, option.Value);
                }
            }
            else if (Contains(HostProperties, option.Name))
            {
                foreach (var pool in options.ConnectionPools)
                {
                    SetPropertyValue(pool.Host, option.Name, option.Value);
                }
            }
            else
            {
                SetPropertyValue(options, option.Name, option.Value);
            }
        }

        var validator = new ProducerOptionsValidator();

        var result = validator.Validate(options);

        result.ThrowIfInvalid();

        return options;
    }

    /// <summary>
    /// Converts a GearQueue connection string to worker options
    /// </summary>
    /// <exception cref="FormatException">A value can't be parsed</exception>
    /// <exception cref="InvalidOperationException">The resulting options are invalid</exception>
    public static WorkerOptions ParseToWorkerOptions(string connectionString)
    {
        var configOptions = GetConfiguration(connectionString);

        var options = new WorkerOptions();

        foreach (var option in configOptions)
        {
            if (IsKey(option.Name, HostsPropertyName))
            {
                options.Hosts = ParseHosts(option.Value)
                    .Select(h => new WorkerHostsOptions
                    {
                        Host = h
                    }).ToList();
            }
            else if (Contains(WorkerHostProperties, option.Name))
            {
                foreach (var optionsHost in options.Hosts)
                {
                    SetPropertyValue(optionsHost, option.Name, option.Value);
                }
            }
            else if (Contains(HostProperties, option.Name))
            {
                foreach (var optionsHost in options.Hosts)
                {
                    SetPropertyValue(optionsHost.Host, option.Name, option.Value);
                }
            }
            else
            {
                SetPropertyValue(options, option.Name, option.Value);
            }
        }

        var validator = new WorkerOptionsValidator();

        var result = validator.Validate(options);

        result.ThrowIfInvalid();

        return options;
    }

    private static List<HostOptions> ParseHosts(string hostsString)
    {
        return hostsString
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseHost)
            .ToList();
    }

    private static HostOptions ParseHost(string host)
    {
        string hostname;
        string? port;

        if (host.StartsWith('['))
        {
            // IPv6 literal: [address] or [address]:port
            var end = host.IndexOf(']');

            if (end < 0)
            {
                throw new FormatException($"Invalid host '{host}': missing ']'");
            }

            hostname = host[1..end];
            var rest = host[(end + 1)..];

            port = rest.Length == 0
                ? null
                : rest.StartsWith(':')
                    ? rest[1..]
                    : throw new FormatException($"Invalid host '{host}'");
        }
        else
        {
            var parts = host.Split(':');

            if (parts.Length > 2)
            {
                throw new FormatException($"Invalid host '{host}': write IPv6 addresses in brackets, e.g. [::1]:4730");
            }

            hostname = parts[0];
            port = parts.Length == 2 ? parts[1] : null;
        }

        return new HostOptions
        {
            Hostname = hostname,
            Port = port is null
                ? DefaultPort
                : int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : throw new FormatException($"Invalid port '{port}' for host '{hostname}'"),
        };
    }

    private static IEnumerable<(string Name, string Value)> GetConfiguration(string connectionString)
    {
        return connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c =>
            {
                // Values may contain '='
                var parts = c.Split('=', 2, StringSplitOptions.TrimEntries);

                return parts.Length == 2 && parts[0].Length > 0
                    ? (parts[0], parts[1])
                    : throw new FormatException($"Invalid connection string segment '{c}', expected Key=Value");
            })
            .GroupBy(o => o.Item1, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            // Order by "Hosts" to create the lists before handling the rest of the properties
            .OrderBy(o => IsKey(o.Item1, HostsPropertyName) ? 0 : 1);
    }

    private static bool IsKey(string name, string key) => string.Equals(name, key, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string[] names, string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static void SetPropertyValue<T>(T obj, string name, string value)
    {
        var property = typeof(T).GetProperty(name, PropertyLookup);

        if (property is null || !property.CanWrite)
        {
            // Not an option of this kind (e.g. a worker option in a string shared with producers)
            return;
        }

        var type = property.PropertyType;
        object? parsed;

        if (type == typeof(int))
        {
            parsed = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue) ? intValue : null;
        }
        else if (type == typeof(bool))
        {
            parsed = bool.TryParse(value, out var boolValue) ? boolValue : null;
        }
        else if (type == typeof(TimeSpan))
        {
            parsed = TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var timeSpanValue) ? timeSpanValue : null;
        }
        else if (type.IsEnum)
        {
            parsed = Enum.TryParse(type, value, ignoreCase: true, out var enumValue) && Enum.IsDefined(type, enumValue!)
                ? enumValue
                : null;
        }
        else if (type == typeof(string))
        {
            parsed = value;
        }
        else
        {
            // Complex properties can't be set from a connection string
            return;
        }

        if (parsed is null)
        {
            throw new FormatException($"Invalid value '{value}' for {property.Name} (expected {Describe(type)})");
        }

        property.SetValue(obj, parsed);
    }

    private static string Describe(Type type) =>
        type == typeof(TimeSpan) ? "a TimeSpan such as 00:00:30"
        : type.IsEnum ? $"one of {string.Join(", ", Enum.GetNames(type))}"
        : type.Name;
}
