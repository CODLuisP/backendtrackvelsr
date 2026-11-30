using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using VelsatBackendAPI.Model;

namespace VelsatBackendAPI.Data.Repositories
{
    public class KilometrosRepository : IKilometrosRepository
    {
        private readonly IDbConnection _defaultConnection;
        private readonly IDbConnection _secondConnection;
        private readonly IDbTransaction _defaultTransaction;
        private readonly IDbTransaction _secondTransaction;

        public KilometrosRepository(IDbConnection defaultConnection, IDbConnection secondConnection, IDbTransaction defaulttransaction, IDbTransaction secondTransaction)
        {
            _defaultConnection = defaultConnection;
            _secondConnection = secondConnection;
            _defaultTransaction = defaulttransaction;
            _secondTransaction = secondTransaction;

        }

        public async Task<KilometrosReporting> GetKmReporting(string fechaini, string fechafin, string deviceID, string accountID)
        {
            accountID = await ObtenerAccountIDCorrecto(deviceID, accountID);

            if (string.IsNullOrEmpty(accountID))
            {
                return new KilometrosReporting
                {
                    Mensaje = $"No se encontró información para el deviceID: {deviceID}"
                };
            }

            var dates = FormatDate(fechaini, fechafin);

            fechaini = dates.dateStart;
            fechafin = dates.dateEnd;

            var resultadoDias = CalcularDias(fechaini, fechafin);

            double numdias = resultadoDias.NumDias;

            if (numdias > 5)
            {
                return new KilometrosReporting
                {
                    Mensaje = "La diferencia entre las fechas es mayor a 5 días; seleccione otra fechas"
                };
            }

            // La depuración mueve los registros de eventdata a las tablas de historicos, pero
            // no se puede asumir en qué fecha lo hace. Por eso se consultan siempre ambos
            // orígenes. El máximo y mínimo de odómetro deben combinarse por dispositivo,
            // no concatenarse.
            var datosHistoricos = ConsultarHistoricosKm(accountID, deviceID, resultadoDias.UnixFechaInicio, resultadoDias.UnixFechaFin);
            var datosEventData = ConsultarEventDataKm(accountID, deviceID, resultadoDias.UnixFechaInicio, resultadoDias.UnixFechaFin);

            var lista = CombinarKilometros(datosHistoricos, datosEventData);

            var kilometrosReporting = new KilometrosReporting
            {
                ListaKilometros = lista
            };

            for (int i = 0; i < kilometrosReporting.ListaKilometros.Count; i++)
            {
                kilometrosReporting.ListaKilometros[i].Item = i + 1;
            }

            if (kilometrosReporting.ListaKilometros.Count == 0)
            {
                return new KilometrosReporting
                {
                    Mensaje = "No se encontro datos disponible en el rango de fechas ingresado"
                };
            }

            return kilometrosReporting;
        }

        private List<KilometrosRecorridos> ConsultarHistoricosKm(string accountID, string deviceID, int unixFechaInicio, int unixFechaFin)
        {
            const string sql = "select tabla from historicos where timeini<=@FechafinUnix and timefin>=@FechainiUnix";

            var nombresTablas = _defaultConnection.Query<Historicos>(sql, new { FechainiUnix = unixFechaInicio, FechafinUnix = unixFechaFin }, transaction: _defaultTransaction).ToList();

            var lista = new List<KilometrosRecorridos>();

            foreach (var nombreTabla in nombresTablas)
            {
                string consultaTabla = nombreTabla.Tabla;

                string sqlR = $@"select deviceID, MAX(odometerKM) AS maximo, MIN(odometerKM) AS minimo, (MAX(odometerKM) - MIN(odometerKM)) as kilometros from {consultaTabla} where accountID = @AccountID and deviceID = @DeviceID and timestamp between @FechainiUnix and @FechafinUnix group by deviceID";

                var datosTabla = _secondConnection.Query<KilometrosRecorridos>(sqlR, new { AccountID = accountID, DeviceID = deviceID, FechainiUnix = unixFechaInicio, FechafinUnix = unixFechaFin }, transaction: _secondTransaction).ToList();

                lista.AddRange(datosTabla);
            }

            return lista;
        }

        private List<KilometrosRecorridos> ConsultarEventDataKm(string accountID, string deviceID, int unixFechaInicio, int unixFechaFin)
        {
            const string sqlEventData = @"select deviceID, MAX(odometerKM) AS maximo, MIN(odometerKM) AS minimo, (MAX(odometerKM) - MIN(odometerKM)) as kilometros from eventdata where accountID = @AccountID and deviceID = @DeviceID and timestamp between @FechainiUnix and @FechafinUnix group by deviceID";

            return _defaultConnection.Query<KilometrosRecorridos>(sqlEventData, new { AccountID = accountID, DeviceID = deviceID, FechainiUnix = unixFechaInicio, FechafinUnix = unixFechaFin }, transaction: _defaultTransaction).ToList();
        }

        private List<KilometrosRecorridos> CombinarKilometros(List<KilometrosRecorridos> a, List<KilometrosRecorridos> b)
        {
            var combinado = new List<KilometrosRecorridos>();

            foreach (var grupo in a.Concat(b).GroupBy(k => k.DeviceId).OrderBy(g => g.Key))
            {
                double maximo = grupo.Max(k => k.Maximo);
                double minimo = grupo.Min(k => k.Minimo);

                combinado.Add(new KilometrosRecorridos
                {
                    DeviceId = grupo.Key,
                    Maximo = maximo,
                    Minimo = minimo,
                    Kilometros = maximo - minimo
                });
            }

            return combinado;
        }

        public async Task<KilometrosReporting> GetAllKmReporting(string fechaini, string fechafin, string accountID)
        {
            var dates = FormatDate(fechaini, fechafin);
            fechaini = dates.dateStart;
            fechafin = dates.dateEnd;

            var resultadoDias = CalcularDias(fechaini, fechafin);
            double numdias = resultadoDias.NumDias;

            if (numdias > 5)
            {
                return new KilometrosReporting
                {
                    Mensaje = "La diferencia entre las fechas es mayor a 5 días; seleccione otra fechas"
                };
            }

            // La lista de unidades se envía explícita en cada consulta para que MySQL use la
            // clave primaria (accountID, deviceID, timestamp). Con una subconsulta solo
            // acota por accountID y recorre la tabla de toda la semana.
            var deviceIDs = _defaultConnection.Query<string>(
                "select deviceID from device where accountID = @AccountID",
                new { AccountID = accountID },
                transaction: _defaultTransaction).ToList();

            var datosHistoricos = ConsultarHistoricosKmAll(accountID, deviceIDs, resultadoDias.UnixFechaInicio, resultadoDias.UnixFechaFin);
            var datosEventData = ConsultarEventDataKmAll(accountID, deviceIDs, resultadoDias.UnixFechaInicio, resultadoDias.UnixFechaFin);

            var lista = CombinarKilometros(datosHistoricos, datosEventData);

            var kilometrosReporting = new KilometrosReporting
            {
                ListaKilometros = lista
            };

            for (int i = 0; i < kilometrosReporting.ListaKilometros.Count; i++)
            {
                kilometrosReporting.ListaKilometros[i].Item = i + 1;
            }

            if (kilometrosReporting.ListaKilometros.Count == 0)
            {
                return new KilometrosReporting
                {
                    Mensaje = "No se encontró datos disponible en el rango de fechas ingresado"
                };
            }

            return kilometrosReporting;
        }

        private List<KilometrosRecorridos> ConsultarHistoricosKmAll(string accountID, List<string> deviceIDs, int unixFechaInicio, int unixFechaFin)
        {
            const string sql = "select tabla from historicos where timeini <= @FechafinUnix and timefin >= @FechainiUnix";
            var nombresTablas = _defaultConnection.Query<Historicos>(sql, new { FechainiUnix = unixFechaInicio, FechafinUnix = unixFechaFin }, transaction: _defaultTransaction).ToList();

            var lista = new List<KilometrosRecorridos>();

            foreach (var nombreTabla in nombresTablas)
            {
                string consultaTabla = nombreTabla.Tabla;

                string sqlR = $"select deviceID, MAX(odometerKM) AS maximo, MIN(odometerKM) AS minimo " +
                    $"from {consultaTabla} where accountID = @AccountID and deviceID in @DeviceIDs and timestamp between @FechainiUnix and @FechafinUnix group by deviceID";

                var parameters = new DynamicParameters();
                parameters.Add("FechainiUnix", unixFechaInicio);
                parameters.Add("FechafinUnix", unixFechaFin);
                parameters.Add("AccountID", accountID);
                parameters.Add("DeviceIDs", deviceIDs);

                var datosTabla = _secondConnection.Query<KilometrosRecorridos>(sqlR, parameters, transaction: _secondTransaction).ToList();
                lista.AddRange(datosTabla);
            }

            return lista;
        }

        private List<KilometrosRecorridos> ConsultarEventDataKmAll(string accountID, List<string> deviceIDs, int unixFechaInicio, int unixFechaFin)
        {
            string sqlEventData = $"select deviceID, MAX(odometerKM) AS maximo, MIN(odometerKM) AS minimo " +
                $"from eventdata where accountID = @AccountID and deviceID in @DeviceIDs and timestamp between @FechainiUnix and @FechafinUnix group by deviceID";

            var parameters = new DynamicParameters();
            parameters.Add("FechainiUnix", unixFechaInicio);
            parameters.Add("FechafinUnix", unixFechaFin);
            parameters.Add("AccountID", accountID);
            parameters.Add("DeviceIDs", deviceIDs);

            return _defaultConnection.Query<KilometrosRecorridos>(sqlEventData, parameters, transaction: _defaultTransaction).ToList();
        }

        public class ResultadosCalculoDias
        {
            public double NumDias { get; set; }
            public int UnixFechaInicio { get; set; }
            public int UnixFechaFin { get; set; }
        }

        public int DateUnix(string fecha)
        {
            fecha = WebUtility.UrlDecode(fecha);

            DateTime fechaTime = DateTime.ParseExact(fecha, "dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

            int unixFecha = (int)(fechaTime.ToUniversalTime() - new DateTime(1970, 1, 1)).TotalSeconds;

            return unixFecha;
        }

        public ResultadosCalculoDias CalcularDias(string fechaI, string fechaF)
        {
            int fechainiUnix = DateUnix(fechaI);
            int fechafinUnix = DateUnix(fechaF);

            int totalsegundos = fechafinUnix - fechainiUnix;
            double numdias = (double)totalsegundos / 86400;

            return new ResultadosCalculoDias
            {
                NumDias = numdias,
                UnixFechaInicio = fechainiUnix,
                UnixFechaFin = fechafinUnix,
            };
        }

        public class ResultDate
        {
            public string dateStart { get; set; }
            public string dateEnd { get; set; }

        }

        public ResultDate FormatDate(string dateS, string dateE)
        {

            DateTime.TryParse(dateS, out DateTime fechaInicio);
            DateTime.TryParse(dateE, out DateTime fechaFin);


            string fechaInicioString = fechaInicio.ToString("dd/MM/yyyy HH:mm");
            string fechaFinString = fechaFin.ToString("dd/MM/yyyy HH:mm");

            return new ResultDate
            {
                dateStart = fechaInicioString,
                dateEnd = fechaFinString,
            };
        }

        private async Task<string> ObtenerAccountIDCorrecto(string deviceID, string accountID)
        {
            const string sqlAccountFromDevice = "SELECT accountID FROM device WHERE deviceID = @DeviceID";

            var newAccountID = _defaultConnection.QueryFirstOrDefault<string>(
                sqlAccountFromDevice,
                new { DeviceID = deviceID },
                transaction: _defaultTransaction);

            if (!string.IsNullOrEmpty(newAccountID))
            {
                return newAccountID; // ✅ Retorna el accountID de la BD
            }
            else
            {
                if (string.IsNullOrEmpty(accountID))
                {
                    return null; // ❌ No se encontró accountID
                }
                return accountID; // ✅ Retorna el accountID del parámetro
            }
        }
    }
}
