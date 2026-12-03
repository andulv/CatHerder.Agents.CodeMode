using System.ComponentModel;

// Fixed test data. No network or external weather service.
internal sealed class LocalWeatherTools
{
    private static readonly Weather[] Data =
    [
        new("Bergen", 7, true),
        new("Amsterdam", 10, true),
        new("Lisbon", 19, false),
        new("Las Palmas", 23, false),
        new("Praia", 27, false),
        new("Bangkok", 31, true)
    ];

    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public string[] ListCities()
    {
        Interlocked.Increment(ref _calls);
        Console.WriteLine("[local] list_cities()");
        return Data.Select(x => x.City).ToArray();
    }

    public async Task<Weather> GetWeatherAsync(
        [Description("City name returned by list_cities.")] string city,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        Console.WriteLine($"[local] get_weather({city}) started");
        // Simulate I/O so concurrent calls are visible.
        await Task.Delay(250, cancellationToken);
        var result = Data.FirstOrDefault(x => string.Equals(x.City, city, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Unknown city.", nameof(city));
        Console.WriteLine($"[local] get_weather({city}) finished");
        return result;
    }
}

internal sealed record Weather(string City, int TemperatureC, bool Rain);
