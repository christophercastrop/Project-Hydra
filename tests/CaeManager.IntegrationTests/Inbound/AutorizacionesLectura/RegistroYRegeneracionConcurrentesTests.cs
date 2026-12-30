using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Fact]
    public async Task El_cotejo_de_salida_con_otro_carne_exige_la_estancia_el_Tenant_la_serie_y_la_ficha_del_Trabajador()
    {
        var (_, portero, anterior) = await PrepararEntradaAutorizadaAsync();
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, anterior)).EsExitoso.Should().BeTrue();
        var entrada = await porteria.RegistrosAcceso.AsNoTracking().SingleAsync();
        await using var gestion = Contexto(_lector.Id);
        var original = await gestion.CredencialesAcceso.SingleAsync();
        original.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _usuarioLector, DateTime.UtcNow);
        await gestion.SaveChangesAsync();
        var nueva = CredencialAcceso.Emitir(new(_contratista.Id, _ana, "Ana Pérez", "12345678Z"),
            _usuarioLector, DateTime.UtcNow, original.Serie);
        gestion.CredencialesAcceso.Add(nueva);
        await gestion.SaveChangesAsync();

        var registros = new RegistroAccesoRepository(porteria);
        (await registros.CoincideIdentidadDeSalidaAsync(entrada.Id, nueva.Id, nueva.Serie, false, default)).Should().BeTrue();
        (await registros.CoincideIdentidadDeSalidaAsync(Guid.NewGuid(), nueva.Id, nueva.Serie, false, default)).Should().BeFalse();
        (await registros.CoincideIdentidadDeSalidaAsync(entrada.Id, nueva.Id, original.Serie, false, default)).Should().BeFalse();
        await using var otro = Contexto(_contratista.Id, _usuarioContratista);
        (await new RegistroAccesoRepository(otro).CoincideIdentidadDeSalidaAsync(
            entrada.Id, nueva.Id, nueva.Serie, false, default)).Should().BeFalse();

        await using var escritura = await porteria.Database.BeginTransactionAsync();
        (await registros.CoincideIdentidadDeSalidaAsync(entrada.Id, nueva.Id, nueva.Serie, true, default)).Should().BeTrue();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var intento = new NpgsqlCommand("""SELECT 1 FROM public."Trabajadores" WHERE "Id" = @id FOR UPDATE NOWAIT""", conexion);
        intento.Parameters.AddWithValue("id", _ana);
        var error = await Assert.ThrowsAsync<PostgresException>(() => intento.ExecuteNonQueryAsync());
        error.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        await escritura.RollbackAsync();
        await intento.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task El_bloqueo_es_compartido_y_exige_la_fila_visible_del_Tenant_propietario_y_el_identificador_pedidos()
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        var registros = new RegistroAccesoRepository(porteria);
        await FluentActions.Awaiting(() => registros.BloquearCredencialAsync(_lector.Id, credencial.Id))
            .Should().ThrowAsync<InvalidOperationException>();
        await using var transaccion = await porteria.Database.BeginTransactionAsync();
        (await registros.BloquearCredencialAsync(_contratista.Id, credencial.Id)).Should().BeFalse();
        (await registros.BloquearCredencialAsync(_lector.Id, Guid.NewGuid())).Should().BeFalse();
        (await registros.BloquearCredencialAsync(_lector.Id, credencial.Id)).Should().BeTrue();

        await using var otra = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        await using var simultanea = await otra.Database.BeginTransactionAsync();
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await new RegistroAccesoRepository(otra).BloquearCredencialAsync(_lector.Id, credencial.Id, limite.Token))
            .Should().BeTrue("dos lecturas compartidas pueden coexistir");

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var ajena = await tec.Database.BeginTransactionAsync();
        (await new RegistroAccesoRepository(tec).BloquearCredencialAsync(_lector.Id, credencial.Id))
            .Should().BeFalse("la RLS oculta la fila aunque se indiquen los dos identificadores correctos");
    }

    [Fact]
    public async Task La_serie_antigua_no_se_combina_con_la_asignacion_que_se_confirma_despues_de_regenerar_en_otro_Centro()
    {
        var (_, portero, anterior) = await PrepararEntradaAutorizadaAsync(serieAnterior: 6);
        var (centroB, pendiente) = await DejarPendienteEnAConCredencialSostenidaPorBAsync();
        var pausa = new PausaAntesDeConsultarAsignaciones();
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso, pausa);
        var entrada = EntrarAsync(porteria, portero, anterior, centroB);
        var pid = await EsperarPausaAsync(pausa.Alcanzada.Task, entrada);

        // La serie 7 ya pasó la comprobación. Sin FOR SHARE se confirman la serie 8 y después la asignación
        // en A antes de reanudar la evaluación de la serie 7. Con el bloqueo, A sigue pendiente al evaluar.
        var cambio = RegenerarYConfirmarAsync();
        bool espero;
        try
        {
            espero = await EsperaAlBloqueanteAsync(pid, cambio);
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await Task.WhenAll(entrada, cambio);
        }

        (await entrada).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        espero.Should().BeTrue("la regeneración debe esperar a que el registro termine de evaluar la serie 7");
        await using var control = Contexto(_lector.Id);
        (await control.RegistrosAcceso.AnyAsync()).Should().BeFalse();
        var actual = await control.CredencialesAcceso.SingleAsync();
        actual.Serie.Should().Be(8);
        (await EntrarAsync(porteria, portero, anterior, centroB)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        (await EntrarAsync(porteria, portero, actual, centroB)).EsExitoso.Should().BeTrue("A ya está confirmada");

        async Task RegenerarYConfirmarAsync()
        {
            await using var gestion = Contexto(_lector.Id, _usuarioLector);
            (await RegenerarAsync(gestion, anterior, gestion)).Valor.Should().Be(8);
            await ConfirmarAsync(gestion, pendiente);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_entrada_y_la_regeneracion_terminan_sin_interbloqueo_incluso_si_se_intercala_la_baja(bool conBaja)
    {
        var (_, portero, anterior) = await PrepararEntradaAutorizadaAsync();
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        // La copia rastreada sigue teniendo la serie inicial cuando el UPDATE de la otra sesión se confirma.
        (await porteria.CredencialesAcceso.AsTracking().SingleAsync()).Serie.Should().Be(anterior.Serie);
        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        await using var centros = Contexto(_lector.Id, _usuarioLector);
        var alcanzada = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardado = new UnidadDeTrabajoDePrueba(async ct =>
        {
            // Con baja, la regeneración retiene el Centro pero aún necesita la credencial. Sin baja, ya la actualizó.
            var filas = conBaja ? 0 : await gestion.SaveChangesAsync(ct);
            alcanzada.TrySetResult(Pid(gestion));
            await soltar.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            return conBaja ? await gestion.SaveChangesAsync(ct) : filas;
        });

        var regeneracion = RegenerarAsync(gestion, anterior, guardado);
        var pid = await EsperarPausaAsync(alcanzada.Task, regeneracion);
        Task baja = Task.CompletedTask;
        Task<Result<RegistroAccesoDto>>? entrada = null;
        try
        {
            if (conBaja)
            {
                await centros.Database.OpenConnectionAsync();
                var centro = await centros.Centros.SingleAsync(c => c.Id == _contrato.CentroId);
                centro.MarcarComoEliminado(_usuarioLector);
                baja = new CentroRepository(centros).GuardarBajasAsync([centro.Id], ct => centros.SaveChangesAsync(ct), default);
                await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, baja, "la baja espera al Centro de la regeneración");
                pid = Pid(centros);
            }

            entrada = EntrarAsync(porteria, portero, anterior);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, entrada,
                conBaja ? "la entrada espera a la baja sin retener la credencial" : "la entrada espera a la serie nueva");
        }
        finally
        {
            soltar.TrySetResult();
            await Task.WhenAll(regeneracion, baja, entrada ?? Task.CompletedTask);
        }

        (await regeneracion).Valor.Should().Be(anterior.Serie + 1);
        (await entrada).Error.Should().Be(conBaja ? AutorizacionInboundErrores.SinCapacidad : RegistroAccesoErrores.CredencialNoValida);
        (await porteria.RegistrosAcceso.AnyAsync()).Should().BeFalse();
    }

    private static async Task<int> EsperarPausaAsync<T>(Task<int> pausa, Task<Result<T>> operacion)
    {
        if (await Task.WhenAny(pausa, operacion).WaitAsync(TimeSpan.FromSeconds(30)) == operacion)
            throw new InvalidOperationException($"La operación terminó antes de la pausa. {(await operacion).Error}");
        return await pausa;
    }

    private sealed class RelojEntrada : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    [Fact]
    public async Task La_entrada_que_cruza_medianoche_durante_el_guardado_exige_otro_escaneo()
    {
        var (_, portero, credencial) = await PrepararEntradaAutorizadaAsync();
        await using var db = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        var reloj = new RelojEntrada();
        db.SavedChanges += (_, _) => reloj.Ahora = reloj.Ahora.AddDays(1);
        var resultado = await EntrarAsync(db, portero, credencial, reloj: reloj);
        resultado.EsFallido.Should().BeTrue();
        await using var control = Contexto(_lector.Id);
        (await control.RegistrosAcceso.AnyAsync()).Should().BeFalse();
    }

    private Task<Result<RegistroAccesoDto>> EntrarAsync(
        CaeManagerDbContext db, Guid portero, CredencialAcceso credencial, Guid? centroB = null, TimeProvider? reloj = null)
    {
        var centro = _contrato.CentroId;
        var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, _lector.Id, papel: PapelActivo.TenantDeOrigen);
        return new RegistrarEntradaCommandHandler(
            centroB is { } b ? new FirmanteQueAcepta(credencial, centro, b) : new FirmanteQueAcepta(credencial, centro),
            new CredencialAccesoRepository(db), new UsuarioControlAccesoCentroRepository(db), db, db, db, db,
            Alcance(), usuario, new AutorizacionInbound(usuario), new RegistroAccesoRepository(db),
            new TransaccionDeComando(db), reloj ?? TimeProvider.System)
            .Handle(new("token", centro, Guid.NewGuid()), CancellationToken.None);
    }

    private Task<Result<int>> RegenerarAsync(CaeManagerDbContext db, CredencialAcceso anterior, IUnitOfWork guardado)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, _lector.Id, papel: PapelActivo.TenantDeOrigen);
        return new RegenerarCredencialCommandHandler(new CredencialAccesoRepository(db), db, db, Alcance(),
            new InvalidadorAlcanceInerte(), usuario, guardado, db, TimeProvider.System, new AutorizacionInbound(usuario))
            .Handle(new(anterior.Id, anterior.Version), CancellationToken.None);
    }

    private async Task<(Guid CentroB, AsignacionTrabajadorContratoAcceso Pendiente)> DejarPendienteEnAConCredencialSostenidaPorBAsync()
    {
        var centro = new Centro(_cliente, _cliente, "Centro B");
        var contrato = ContratoAcceso.Crear(_cliente, centro.Id, _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_contratista.Id);
        await using (var siembra = Contexto(_lector.Id))
        {
            siembra.Centros.Add(centro);
            siembra.ContratosAcceso.Add(contrato);
            await siembra.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(siembra, centro.Id, _pedidos);
        }

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var enB = Asignar(contrato);
        tec.AsignacionesTrabajadorContratoAcceso.Add(enB);
        await tec.SaveChangesAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        await ConfirmarAsync(tce, enB);
        var evidencia = await CrearRegistro(tce, tce)
            .Handle(new(contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        evidencia.EsExitoso.Should().BeTrue();

        var previa = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.ContratoAccesoId == _contrato.Id);
        previa.Retirar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        var pendiente = Asignar(_contrato);
        tec.AsignacionesTrabajadorContratoAcceso.Add(pendiente);
        await tec.SaveChangesAsync();
        return (centro.Id, pendiente);

        AsignacionTrabajadorContratoAcceso Asignar(ContratoAcceso destino) =>
            AsignacionTrabajadorContratoAcceso.Asignar(_lector.Id, destino.Id, destino.CentroId, _ana, _usuarioContratista, DateTime.UtcNow);
    }

    private static async Task ConfirmarAsync(CaeManagerDbContext db, AsignacionTrabajadorContratoAcceso asignacion) =>
        (await new DecisorAsignacionTrabajadorTceEnBase(db)
            .DecidirAsync(asignacion.ContratoAccesoId, asignacion.Id, confirmar: true))
            .Should().Be(RespuestaDecisionAsignacion.Confirmada);

    private sealed class PausaAntesDeConsultarAsignaciones : DbCommandInterceptor
    {
        public TaskCompletionSource<int> Alcanzada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("app_inbound_tce_coteja_identidad", StringComparison.Ordinal))
            {
                Alcanzada.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID);
                await Soltar.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
            return result;
        }
    }
}
