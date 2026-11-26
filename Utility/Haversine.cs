using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace IndoorCO2MapAppV2.Utility
{
    class Haversine
    {
        public const double R = 6372.8; // Radius of the Earth in kilometers

        public static double GetDistanceInMeters(double lat1, double lon1, double lat2, double lon2)
        {
            // No logging here: this runs in loops (every airport, every route vertex), and a
            // log line per call stalled the UI, badly so with a debugger attached.
            lat1 = ToRadians(lat1);
            lat2 = ToRadians(lat2);
            double dLat = lat2 - lat1;
            double dLon = ToRadians(lon2 - lon1);

            double a = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Pow(Math.Sin(dLon / 2), 2) * Math.Cos(lat1) * Math.Cos(lat2);
            double c = 2 * Math.Asin(Math.Sqrt(a));
            return R * c * 1000; // Return distance in meters
        }

        private static double ToRadians(double angle)
        {
            return angle * (Math.PI / 180);
        }
    }
}
