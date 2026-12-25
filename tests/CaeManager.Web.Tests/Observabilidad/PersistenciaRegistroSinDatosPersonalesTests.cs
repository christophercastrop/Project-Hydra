using System.Data;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.ContextoRls;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CaeManager.Web.Tests.Observabilidad;

public class PersistenciaRegistroSinDatosPersonalesTests
{
    private const string Correo = "persona@ejemplo.test";

    [Fact]
    public async Task El_chequeo_de_clave_Rls_registra_el_diagnostico_y_devuelve_Degraded_sin_excepcion()
    {
        var registro = new RegistroQueCapturaTodo<ClaveContextoRlsHealthCheck>();
        var chequeo = new ClaveContextoRlsHealthCheck(() => throw new IOException(Correo),
            new EphemeralDataProtectionProvider(), TimeProvider.System, registro);

        var resultado = await chequeo.CheckHealthAsync(new HealthCheckContext());

        resultado.Status.Should().Be(HealthStatus.Degraded);
        resultado.Description.Should().Be("No se pudo leer la clave del contexto RLS.");
        resultado.Exception.Should().BeNull();
        Comprobar(registro, LogLevel.Error,
            "No se pudo leer la clave del contexto RLS: solo se firma si el proceso conserva una clave anterior vigente.",
            "CodigoError=ContextoRls.LecturaClaveFallida", nameof(IOException));
    }

    [Fact]
    public async Task El_firmante_registra_la_base_y_el_diagnostico_sin_firmar()
    {
        const string nombreBase = "base-interna-prueba";
        var registro = new RegistroQueCapturaTodo<FirmanteContextoRls>();
        var firmante = new FirmanteContextoRls(null, new ProteccionQueFalla(), TimeProvider.System,
            FirmanteContextoRls.TtlPorDefecto, FirmanteContextoRls.RotacionPorDefecto, registro);
        await using var conexion = new NpgsqlConnection($"Host=localhost;Database={nombreBase}");

        var pendiente = await firmante.FirmarAsync(conexion, new ContextoSesionRls(null, null, null, "prueba"), default);

        pendiente.Token.Should().BeEmpty();
        // Misma composición que FirmanteContextoRls: sin abrir, Npgsql no rellena Host ni Port.
        var baseDeDatos = $"{conexion.Host}:{conexion.Port}/{conexion.Database}";
        Comprobar(registro, LogLevel.Error, $"Contexto RLS sin firmar en {baseDeDatos}: no se pudo leer ni registrar la clave.",
            "CodigoError=ContextoRls.PreparacionClaveFallida", nameof(IOException))
            .Should().Contain($"BaseDeDatos={baseDeDatos}");
    }

    [Fact]
    public async Task La_lectura_de_la_politica_de_extension_registra_el_Tenant_propietario_y_rechaza_la_credencial()
    {
        var tenantId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<GeneracionPoliticaExtension>();
        await using var db = CrearContexto(new LecturaQueFalla(new IOException(Correo)), tenantId);

        var resultado = await new GeneracionPoliticaExtension(db, registro).LeerAsync(tenantId);

        resultado.Should().BeNull();
        Comprobar(registro, LogLevel.Warning,
            $"No se pudo leer la generación de la política de la extensión del Tenant propietario {tenantId}: se rechaza la credencial.",
            $"TenantId={tenantId}", nameof(IOException));
    }

    [Fact]
    public async Task El_fallo_de_auditoria_de_dato_sensible_registra_el_tipo_y_el_Id_y_descarta_la_fila_pendiente()
    {
        var registro = new RegistroQueCapturaTodo<RegistroAccesoDatoSensibleRepository>();
        var fallo = new IOException(Correo);
        await using var db = CrearContexto(new GuardadoQueFalla(fallo), Guid.NewGuid());
        var fila = new RegistroAuditoria(nameof(CredencialAccesoEmpresa), Guid.NewGuid(), RegistroAuditoria.AccionAccesoDatoSensible,
            null, null, null, TipoActorAuditoria.Sistema);
        var repositorio = new RegistroAccesoDatoSensibleRepository(db, registro);

        var excepcion = await FluentActions.Awaiting(() => repositorio.GuardarAsync(fila)).Should().ThrowAsync<IOException>();

        excepcion.Which.Should().BeSameAs(fallo);
        db.Entry(fila).State.Should().Be(EntityState.Detached);
        Comprobar(registro, LogLevel.Warning,
            $"No se pudo registrar el acceso a dato sensible {fila.EntidadTipo} {fila.EntidadId}; el dato no se entrega.",
            $"EntidadId={fila.EntidadId}", nameof(IOException)).Should().Contain($"EntidadTipo={fila.EntidadTipo}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_auditoria_de_documento_denegada_registra_el_Documento_y_la_Sesion_Privilegiada_si_existe(bool privilegiada)
    {
        var sesionId = Guid.NewGuid();
        var documentoId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<RegistroAccesoDocumentoSensibleRepository>();
        var fallo = new PostgresException(Correo, "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege);
        IInterceptor interceptor = privilegiada
            ? new LecturaQueFalla(fallo)
            : new GuardadoQueFalla(new DbUpdateException(Correo, fallo));
        await using var db = CrearContexto(interceptor, Guid.NewGuid());
        var fila = new RegistroAccesoDocumentoSensible(documentoId, SensibilidadDocumental.DatosPersonales,
            TipoAccesoDocumentoSensible.Apertura, null, null,
            privilegiada ? TipoViaAccesoAuditoria.SesionPrivilegiada : TipoViaAccesoAuditoria.Normal,
            privilegiada ? sesionId : null, TipoActorAuditoria.Persona);

        (await new RegistroAccesoDocumentoSensibleRepository(db, registro).GuardarAsync(fila)).Should().BeFalse();

        var texto = privilegiada
            ? $"No se pudo registrar el acceso a {documentoId} en la Sesión Privilegiada {sesionId}. El documento no se sirve."
            : $"No se pudo registrar el acceso a {documentoId}: la conexión no tiene privilegio de escritura. El documento no se sirve.";
        var contenido = Comprobar(registro, LogLevel.Error, texto, $"RecursoId={documentoId}",
            privilegiada ? nameof(PostgresException) : nameof(DbUpdateException));
        contenido.Should().Contain("PostgresException (SqlState: 42501)");
        if (privilegiada)
            contenido.Should().Contain($"SesionId={sesionId}");
        else
            db.Entry(fila).State.Should().Be(EntityState.Detached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_fallo_de_cierre_Rls_registra_el_diagnostico_del_cierre_retenido_y_del_fisico_si_falla(bool fallaCierreFisico)
    {
        var registro = new RegistroQueCapturaTodo<TenantRlsConnectionInterceptor>();
        var puerta = new PuertaAccesoDatos();
        var interceptor = new TenantRlsConnectionInterceptor(null!, null!, null!, null!, puerta, registro);
        await using var conexion = new ConexionConCierreConfigurable { Fallar = fallaCierreFisico };
        var opciones = new DbContextOptionsBuilder().UseSqlite(conexion)
            .AddInterceptors(new ComandoConRetencion(interceptor), new CierreRelacionalQueFalla()).Options;
        await using var db = new DbContext(opciones);

        Func<Task> operar = () => puerta.EjecutarAsync(() => db.Database.ExecuteSqlRawAsync("SELECT 1"));
        if (fallaCierreFisico)
            (await operar.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().HaveCount(2);
        else
            await operar();

        Comprobar(registro, LogLevel.Warning,
            "No se pudo cerrar la conexión retenida por la operación; se cierra la conexión física.",
            "CodigoError=ContextoRls.CierreConexionRetenidaFallido", nameof(IOException));
        if (fallaCierreFisico)
            Comprobar(registro, LogLevel.Error, "No se pudo cerrar la conexión física retenida por la operación.",
                "CodigoError=ContextoRls.CierreConexionFisicaFallido", nameof(InvalidOperationException));
        else
            conexion.State.Should().Be(ConnectionState.Closed);
    }

    private static CaeManagerDbContext CrearContexto(IInterceptor interceptor, Guid tenantId) =>
        new(new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseSqlite("Data Source=:memory:").AddInterceptors(interceptor).Options,
            new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = tenantId });

    private static string Comprobar<T>(RegistroQueCapturaTodo<T> registro, LogLevel nivel,
        string texto, string correlacion, string tipo)
    {
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        var contenido = registro.Entradas.Should().ContainSingle(entrada => entrada.Nivel == nivel).Which.Contenido;
        contenido.Should().Contain(texto).And.Contain(correlacion).And.Contain($"Diagnostico={tipo}");
        return contenido;
    }

    private sealed class ProteccionQueFalla : IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => throw new IOException(Correo);
    }

    private sealed class LecturaQueFalla(Exception fallo) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) => throw fallo;
    }

    private sealed class GuardadoQueFalla(Exception fallo) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw fallo;
    }

    private sealed class ComandoConRetencion(IDbCommandInterceptor interceptor) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
            => interceptor.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private sealed class CierreRelacionalQueFalla : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result) => throw new IOException(Correo);
    }

    private sealed class ConexionConCierreConfigurable() : SqliteConnection("Data Source=:memory:")
    {
        public bool Fallar { get; set; }

        public override Task CloseAsync()
        {
            if (!Fallar)
                return base.CloseAsync();

            Fallar = false;
            throw new InvalidOperationException(Correo);
        }
    }
}
