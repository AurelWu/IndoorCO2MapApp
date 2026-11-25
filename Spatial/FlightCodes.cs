using System.Text.RegularExpressions;

namespace IndoorCO2MapAppV2.Spatial
{
    /// <summary>
    /// Numeric IDs for flights, which have no OSM element to point at. Each character becomes a
    /// two-digit pair — digit 0–9 → 10–19, letter A–Z → 20–45 — so no pair starts with 0 and a
    /// pair shows at a glance whether it was a digit or a letter. Agreed with the backend, which
    /// stores the result as a bigint: airports as their IATA code (FRA → 253720), flights as
    /// airline + number padded to 4 digits + optional suffix (LH 400 → 31270400).
    /// </summary>
    internal static class FlightCodes
    {
        /// <summary>Route type ("lt") of a flight in uploads.</summary>
        public const string RouteType = "f";

        /// <summary>Value of the recording's "vehicleType" for a flight.</summary>
        public const string VehicleType = "flight";

        public static int EncodeChar(char c) => c switch
        {
            >= '0' and <= '9' => 10 + (c - '0'),
            >= 'A' and <= 'Z' => 20 + (c - 'A'),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c, "only 0-9 and A-Z can be encoded"),
        };

        public static long EncodeChars(string s)
        {
            long result = 0;
            foreach (char c in s)
                result = result * 100 + EncodeChar(c);
            return result;
        }
    }

    /// <summary>A flight number as printed on a boarding pass: "LH 400", "4U 1234", "BA 123A".</summary>
    public readonly partial record struct FlightNumber(string Airline, int Number, char? Suffix)
    {
        public string Display => $"{Airline} {Number}{Suffix}";

        public long Encoded
        {
            get
            {
                long value = FlightCodes.EncodeChars(Airline) * 10_000 + Number;
                return Suffix is char s ? value * 100 + FlightCodes.EncodeChar(s) : value;
            }
        }

        /// <summary>
        /// Accepts any case and spacing ("lh400"). The airline is the 2-character IATA code;
        /// it may contain a digit (4U, 6E) but not two. 3-letter ICAO codes are rejected.
        /// </summary>
        public static bool TryParse(string? text, out FlightNumber flight)
        {
            flight = default;
            var m = Pattern().Match(text?.ToUpperInvariant() ?? "");
            if (!m.Success) return false;

            string airline = m.Groups[1].Value;
            int number = int.Parse(m.Groups[2].Value);
            if ((char.IsAsciiDigit(airline[0]) && char.IsAsciiDigit(airline[1])) || number == 0)
                return false;

            flight = new FlightNumber(airline, number, m.Groups[3].Success ? m.Groups[3].Value[0] : null);
            return true;
        }

        [GeneratedRegex(@"^\s*([A-Z0-9]{2})\s*([0-9]{1,4})\s*([A-Z])?\s*$")]
        private static partial Regex Pattern();
    }
}
