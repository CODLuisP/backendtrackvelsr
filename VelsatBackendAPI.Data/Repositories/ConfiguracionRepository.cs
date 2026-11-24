using Dapper;
using System;
using System.Data;
using System.Threading.Tasks;
using VelsatBackendAPI.Model.Configuracion;

namespace VelsatBackendAPI.Data.Repositories
{
    // Vive bajo DefaultConnection (esquema gts): ahí está `usuarios`.
    public class ConfiguracionRepository : IConfiguracionRepository
    {
        private readonly IDbConnection _defaultConnection;
        private readonly IDbTransaction _defaultTransaction;

        public ConfiguracionRepository(IDbConnection defaultConnection, IDbTransaction defaultTransaction)
        {
            _defaultConnection = defaultConnection;
            _defaultTransaction = defaultTransaction;
        }

        // Mismo criterio que AdminRepository.InsertUser: timestamp Unix en hora de Perú (UTC-5).
        private static int NowUnixPeru()
        {
            var peruTime = DateTime.UtcNow.AddHours(-5);
            return (int)((DateTimeOffset)peruTime).ToUnixTimeSeconds();
        }

        private static long NowUnixUtc() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        public Task<PerfilCuenta?> GetPerfilAsync(string accountID)
        {
            const string sql = @"SELECT accountID, displayName, description, contactName, contactPhone, contactEmail,
                                        addressLine1, addressLine2, addressLine3, addressCity, addressState,
                                        addressPostalCode, addressCountry
                                 FROM usuarios WHERE accountID = @AccountID LIMIT 1";
            return _defaultConnection.QueryFirstOrDefaultAsync<PerfilCuenta?>(sql, new { AccountID = accountID }, _defaultTransaction);
        }

        public Task<int> UpdatePerfilAsync(string accountID, ActualizarPerfilRequest p)
        {
            const string sql = @"UPDATE usuarios SET
                                    displayName = @DisplayName, contactName = @ContactName,
                                    contactPhone = @ContactPhone, contactEmail = @ContactEmail,
                                    addressLine1 = @AddressLine1, addressLine2 = @AddressLine2, addressLine3 = @AddressLine3,
                                    addressCity = @AddressCity, addressState = @AddressState,
                                    addressPostalCode = @AddressPostalCode, addressCountry = @AddressCountry,
                                    lastUpdateTime = @Now
                                 WHERE accountID = @AccountID";
            return _defaultConnection.ExecuteAsync(sql, new
            {
                AccountID = accountID,
                p.DisplayName, p.ContactName, p.ContactPhone, p.ContactEmail,
                p.AddressLine1, p.AddressLine2, p.AddressLine3,
                p.AddressCity, p.AddressState, p.AddressPostalCode, p.AddressCountry,
                Now = NowUnixPeru()
            }, _defaultTransaction);
        }

        public Task<int> CambiarPasswordAsync(string accountID, string passwordActual, string passwordNueva)
        {
            // BINARY: la comparación por defecto de MySQL no distingue mayúsculas de minúsculas.
            const string sql = @"UPDATE usuarios SET password = @Nueva, passwdChangeTime = @Now, lastUpdateTime = @Now
                                 WHERE accountID = @AccountID AND password = BINARY @Actual";
            return _defaultConnection.ExecuteAsync(sql, new
            {
                AccountID = accountID,
                Actual = passwordActual,
                Nueva = passwordNueva,
                Now = NowUnixPeru()
            }, _defaultTransaction);
        }

        // ------------------------------------------------ RESET DE CONTRASEÑA POR ENLACE

        public Task<ContactoCuenta?> GetContactoAsync(string accountID)
        {
            const string sql = @"SELECT accountID, displayName, contactEmail
                                 FROM usuarios WHERE accountID = @AccountID LIMIT 1";
            return _defaultConnection.QueryFirstOrDefaultAsync<ContactoCuenta?>(sql, new { AccountID = accountID }, _defaultTransaction);
        }

        public async Task<bool> HayResetRecienteAsync(string accountID, int segundos)
        {
            const string sql = @"SELECT COUNT(*) FROM password_reset_tokens
                                 WHERE accountID = @AccountID AND created_at > @Desde";
            var n = await _defaultConnection.ExecuteScalarAsync<int>(sql,
                new { AccountID = accountID, Desde = NowUnixUtc() - segundos }, _defaultTransaction);
            return n > 0;
        }

        // Invalida los tokens pendientes de la cuenta y guarda el nuevo (solo hay un enlace vigente a la vez).
        public async Task CrearResetTokenAsync(string accountID, string tokenHash, int minutosValidez)
        {
            var now = NowUnixUtc();

            await _defaultConnection.ExecuteAsync(
                "UPDATE password_reset_tokens SET used_at = @Now WHERE accountID = @AccountID AND used_at IS NULL",
                new { AccountID = accountID, Now = now }, _defaultTransaction);

            await _defaultConnection.ExecuteAsync(
                @"INSERT INTO password_reset_tokens (accountID, token_hash, created_at, expires_at)
                  VALUES (@AccountID, @TokenHash, @Now, @Expira)",
                new { AccountID = accountID, TokenHash = tokenHash, Now = now, Expira = now + minutosValidez * 60L },
                _defaultTransaction);
        }

        // Valida el token (vigente y sin usar), cambia la contraseña y lo marca como usado. Devuelve false si no es válido.
        public async Task<bool> ConsumirResetTokenAsync(string tokenHash, string passwordNueva)
        {
            var now = NowUnixUtc();

            var accountID = await _defaultConnection.QueryFirstOrDefaultAsync<string?>(
                @"SELECT accountID FROM password_reset_tokens
                  WHERE token_hash = @TokenHash AND used_at IS NULL AND expires_at > @Now
                  LIMIT 1 FOR UPDATE",
                new { TokenHash = tokenHash, Now = now }, _defaultTransaction);

            if (accountID == null)
                return false;

            var rows = await _defaultConnection.ExecuteAsync(
                @"UPDATE usuarios SET password = @Nueva, passwdChangeTime = @NowPeru, lastUpdateTime = @NowPeru
                  WHERE accountID = @AccountID",
                new { AccountID = accountID, Nueva = passwordNueva, NowPeru = NowUnixPeru() }, _defaultTransaction);

            if (rows == 0)
                return false;

            // Quedan inutilizados este y cualquier otro token pendiente de la cuenta.
            await _defaultConnection.ExecuteAsync(
                "UPDATE password_reset_tokens SET used_at = @Now WHERE accountID = @AccountID AND used_at IS NULL",
                new { AccountID = accountID, Now = now }, _defaultTransaction);

            return true;
        }
    }
}
