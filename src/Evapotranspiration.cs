using System;
using System.Collections.Generic;
using System.Linq;

namespace Landis.Library.Climate
{
    internal static class Evapotranspiration
    {
        internal static List<double> CalculatePotentialEvapotranspirationThornwaite(List<double> monthlyTemp, List<double> monthlyDayLightHours)
        {
            // Calculate potential evapotranspiration using the Thornwaite method.

            // Calculate Heat index first because it depends on monthly mean temps throughout the entire year at a given location
            var heatIndex = monthlyTemp.Sum(x => Math.Pow(Math.Max(0.0, x) / 5.0, 1.514));
            var alpha = 0.000000675 * Math.Pow(heatIndex, 3.0) - 0.0000771 * Math.Pow(heatIndex, 2.0) + 0.01792 * heatIndex + 0.49239;

            // calculate PET for each month using the heat index from above
            var monthlyPET = new List<double>();
            for (var month = 0; month < 12; ++month)
            {
                // alpha term in Thornwaite equation depends solely on the heat index
                var pet = 16.0 * (monthlyDayLightHours[month] / 12.0) * (Climate.DaysInMonth[month] / 30.0) * Math.Pow(10.0 * Math.Max(0.0, monthlyTemp[month]) / heatIndex, alpha) / 10.0;  // equation by Thornwaite divided by 10 to get cm
                monthlyPET.Add(pet);
            }

            return monthlyPET;
        }

        /// <summary>
        /// Sets PET (cm per record) on every record that has none. Daily records are taken in day-of-year order;
        /// monthly records are evaluated on the middle day of the month and multiplied by its days.
        /// </summary>
        internal static void CalculatePotentialEvapotranspirationPenmanMonteith(List<ClimateRecord> records, TimeSeriesTimeStep timeStep, double latitude, double pressure)
        {
            for (var i = 0; i < records.Count; ++i)
            {
                var record = records[i];
                if (!double.IsNaN(record.PET)) continue;

                int dayOfYear;
                double days;
                if (timeStep == TimeSeriesTimeStep.Monthly)
                {
                    dayOfYear = Climate.MiddleDayOfMonth[i % 12] + 1;
                    days = Climate.DaysInMonth[i % 12];
                }
                else
                {
                    dayOfYear = i + 1;
                    days = 1.0;
                }

                record.PET = days * ReferenceEvapotranspiration(record, dayOfYear, latitude, pressure) / 10.0;     // mm/day -> cm
            }
        }

        /// <summary>
        /// FAO-56 Penman-Monteith grass reference evapotranspiration, mm/day.
        /// </summary>
        /// <param name="pressure">Atmospheric pressure, kPa (the climate configuration's AtmosphericPressure).</param>
        private static double ReferenceEvapotranspiration(ClimateRecord r, int dayOfYear, double latitude, double pressure)
        {
            // Hargreaves radiation coefficient kRs (FAO-56 eq. 50): 0.16 for interior sites, 0.19 for coastal ones.
            const double RadiationCoefficient = 0.16;

            // Wind speed at 2 m when the climate file has none, m/s (FAO-56 p. 56).
            const double DefaultWindSpeed = 2.0;

            // Height of the wind speed in the climate file, m. gridMET, NEX-GDDP-CMIP6 and most reanalyses give 10 m wind.
            const double WindHeight = 10.0;

            var tmax = Math.Max(r.MaxTemp, r.MinTemp);
            var tmin = Math.Min(r.MaxTemp, r.MinTemp);
            var tmean = 0.5 * (tmax + tmin);

            // elevation implied by the pressure, m (FAO-56 eq. 7 inverted); used for clear-sky radiation
            var elevation = 293.0 / 0.0065 * (1.0 - Math.Pow(pressure / 101.3, 1.0 / 5.26));

            // extraterrestrial and clear-sky radiation, MJ/m2/day (FAO-56 eq. 21-25, 37)
            var phi = latitude * Math.PI / 180.0;
            var dr = 1.0 + 0.033 * Math.Cos(2.0 * Math.PI * dayOfYear / 365.0);
            var decl = 0.409 * Math.Sin(2.0 * Math.PI * dayOfYear / 365.0 - 1.39);
            var ws = Math.Acos(Math.Max(-1.0, Math.Min(1.0, -Math.Tan(phi) * Math.Tan(decl))));
            var ra = 24.0 * 60.0 / Math.PI * 0.0820 * dr * (ws * Math.Sin(phi) * Math.Sin(decl) + Math.Cos(phi) * Math.Cos(decl) * Math.Sin(ws));
            ra = Math.Max(ra, 0.0);
            var rso = (0.75 + 2e-5 * elevation) * ra;

            // incoming shortwave radiation, MJ/m2/day: from the file (W/m2, daily mean), else from the temperature range
            var rs = !double.IsNaN(r.ShortWaveRadiation) && r.ShortWaveRadiation >= 0.0
                ? r.ShortWaveRadiation * 0.0864
                : RadiationCoefficient * Math.Sqrt(tmax - tmin) * ra;
            rs = Math.Min(rs, rso);

            // vapour pressures, kPa (FAO-56 eq. 11-19, 48)
            var esTmax = SaturationVapourPressure(tmax);
            var esTmin = SaturationVapourPressure(tmin);
            var es = 0.5 * (esTmax + esTmin);
            double ea;
            if (!double.IsNaN(r.MinRH) && !double.IsNaN(r.MaxRH))
                ea = 0.5 * (esTmin * r.MaxRH / 100.0 + esTmax * r.MinRH / 100.0);
            else if (!double.IsNaN(r.DewPoint))
                ea = SaturationVapourPressure(r.DewPoint);      // dew point is also filled from specific humidity when the file has that
            else if (!double.IsNaN(r.RH))
                ea = r.RH / 100.0 * es;
            else
                ea = esTmin;
            ea = Math.Max(Math.Min(ea, es), 0.0);

            // net radiation, MJ/m2/day (FAO-56 eq. 38-40); soil heat flux is taken as 0 for days and months
            var rns = 0.77 * rs;
            var cloudiness = rso > 0.0 ? 1.35 * rs / rso - 0.35 : 0.0;
            var rnl = 4.903e-9 * 0.5 * (Math.Pow(tmax + 273.16, 4) + Math.Pow(tmin + 273.16, 4)) * (0.34 - 0.14 * Math.Sqrt(ea)) * cloudiness;
            var rn = rns - rnl;

            // wind speed at 2 m, m/s (FAO-56 eq. 47); the file's wind speed is held in km/h
            var u2 = !double.IsNaN(r.WindSpeed) && r.WindSpeed >= 0.0
                ? r.WindSpeed / 3.6 * 4.87 / Math.Log(67.8 * WindHeight - 5.42)
                : DefaultWindSpeed;

            var delta = 4098.0 * SaturationVapourPressure(tmean) / Math.Pow(tmean + 237.3, 2);
            var gamma = 0.000665 * pressure;

            var eto = (0.408 * delta * rn + gamma * 900.0 / (tmean + 273.0) * u2 * (es - ea)) / (delta + gamma * (1.0 + 0.34 * u2));
            return Math.Max(eto, 0.0);
        }

        private static double SaturationVapourPressure(double t) => 0.6108 * Math.Exp(17.27 * t / (t + 237.3));
    }
}
