using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Revision_por_fin_relee_la_vigencia_tras_esperar_a_la_renovacion(bool confirmarRenovacion, bool otroSinEvidencia)
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        var inicial = await EmitirParaAnaAsync();
        await using var gestion = Contexto(_lector.Id);
        var contrato = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _vigente.Id);
        var renovable = contrato;
        if (otroSinEvidencia)
        {
            renovable = await gestion.ContratosAcceso.SingleAsync(c => c.Id == _sinAutorizacion.Id);
            await using var tec = Contexto(_contratista.Id, _usuarioContratista);
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, renovable.Id, renovable.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
            await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
            renovable.Actualizar(_hoy.AddDays(-1), CambioNotasContrato.Conservar, _usuarioLector, DateTime.UtcNow);
        }
        contrato.Actualizar(_hoy.AddDays(-1), CambioNotasContrato.Conservar, _usuarioLector, DateTime.UtcNow);
        await gestion.SaveChangesAsync();

        var usuario = GestorInbound(_usuarioLector);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var operaciones = new OperacionesCredencial(db, _lector.Id, usuario);
        var panel = await operaciones.ConsultarAsync(_vigente.Id);
        panel!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana).RevisarRevocacionPorFin.Should().BeTrue();

        await using var tx = await gestion.Database.BeginTransactionAsync();
        renovable.Renovar(_hoy.AddDays(20), _usuarioLector, DateTime.UtcNow);
        await gestion.SaveChangesAsync();
        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var revocar = operaciones.RevocarPorFinAsync(inicial, contrato.Id, plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, revocar, "el fin de la relación espera a la renovación");
        }
        finally
        {
            if (confirmarRenovacion)
                await tx.CommitAsync();
            else
                await tx.RollbackAsync();
            resultado = await revocar;
        }
        resultado.EsExitoso.Should().Be(!confirmarRenovacion);
        if (confirmarRenovacion)
            resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
        await using var lectura = Contexto(_lector.Id);
        var final = await lectura.CredencialesAcceso.SingleAsync(c => c.Id == inicial.Id);
        final.Estado.Should().Be(confirmarRenovacion ? EstadoCredencialAcceso.Emitida : EstadoCredencialAcceso.Revocada);
        final.RevocadaPorUsuarioId.Should().Be(confirmarRenovacion ? null : _usuarioLector);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Regenerar_y_revocar_con_la_misma_version_solo_una_confirma(bool ganaRegeneracion)
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        var segundoId = Guid.NewGuid();
        await using (var siembra = Contexto(_lector.Id))
        {
            var rol = await siembra.Roles.SingleAsync(r => r.Name == Roles.GestorCae);
            Cuenta(siembra, segundoId, _lector.Id, rol.Id);
            await siembra.SaveChangesAsync();
        }

        var inicial = await EmitirParaAnaAsync();
        var primero = GestorInbound(_usuarioLector);
        var segundo = GestorInbound(segundoId);
        await using var dbRegenerar = Contexto(_lector.Id, usuarioActual: primero);
        await using var dbRevocar = Contexto(_lector.Id, usuarioActual: segundo);
        var barrera = new BarreraGuardado();
        var regenerar = new OperacionesCredencial(dbRegenerar, _lector.Id, primero, new Guardado(dbRegenerar, barrera, ganaRegeneracion));
        var revocar = new OperacionesCredencial(dbRevocar, _lector.Id, segundo, new Guardado(dbRevocar, barrera, !ganaRegeneracion));

        // Ambos handlers ya han leído y comprobado la misma versión cuando llegan al guardado.
        var regeneracion = regenerar.RegenerarAsync(inicial);
        var revocacion = revocar.RevocarAsync(inicial);
        await Task.WhenAll(regeneracion, revocacion);
        Result ganador = ganaRegeneracion ? await regeneracion : await revocacion;
        Result perdedor = ganaRegeneracion ? await revocacion : await regeneracion;
        ganador.EsExitoso.Should().BeTrue();
        perdedor.EsExitoso.Should().BeFalse();
        perdedor.Error.Codigo.Should().Be(CredencialAccesoErrores.Conflicto.Codigo);
        var descartado = ganaRegeneracion ? dbRevocar : dbRegenerar;
        descartado.ChangeTracker.Entries<CredencialAcceso>().Should().BeEmpty();

        await using var lectura = Contexto(_lector.Id, usuarioActual: primero);
        var final = await lectura.CredencialesAcceso.SingleAsync();
        final.Id.Should().Be(inicial.Id);
        final.Version.Should().NotBe(inicial.Version);
        final.Serie.Should().Be(ganaRegeneracion ? 2 : 1);
        final.Estado.Should().Be(ganaRegeneracion ? EstadoCredencialAcceso.Emitida : EstadoCredencialAcceso.Revocada);
        final.RegeneradaPorUsuarioId.Should().Be(ganaRegeneracion ? _usuarioLector : null);
        final.RevocadaPorUsuarioId.Should().Be(ganaRegeneracion ? null : segundoId);
        final.MotivoRevocacion.Should().Be(ganaRegeneracion ? null : MotivoRevocacionCredencial.PerdidaOExtravio);
        if (ganaRegeneracion)
            (await regeneracion).Valor.Should().Be(final.Serie);

        // Al reintentar con la versión de pantalla, el conflicto debe detectarse antes de guardar.
        var nuevaLectura = new OperacionesCredencial(descartado, _lector.Id, ganaRegeneracion ? segundo : primero);
        var reintento = ganaRegeneracion ? await nuevaLectura.RevocarAsync(inicial) : await nuevaLectura.RegenerarAsync(inicial);
        reintento.EsExitoso.Should().BeFalse();
        reintento.Error.Codigo.Should().Be(CredencialAccesoErrores.Conflicto.Codigo);
    }

    private sealed class BarreraGuardado
    {
        public TaskCompletionSource SegundoListo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PrimeroGuardado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Guardado(CaeManagerDbContext db, BarreraGuardado barrera, bool primero) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var limite = TimeSpan.FromSeconds(30);
            if (!primero)
            {
                barrera.SegundoListo.SetResult();
                await barrera.PrimeroGuardado.Task.WaitAsync(limite, cancellationToken);
                return await db.SaveChangesAsync(cancellationToken);
            }

            await barrera.SegundoListo.Task.WaitAsync(limite, cancellationToken);
            try
            {
                return await db.SaveChangesAsync(cancellationToken);
            }
            finally
            {
                barrera.PrimeroGuardado.SetResult();
            }
        }
    }

    private CurrentUserServiceFalso GestorInbound(Guid usuarioId, bool porOperacion = true) =>
        new(usuarioId, Roles.GestorCae, _lector.Id, porOperacion: porOperacion, papel: PapelActivo.Inbound);

    [Fact]
    public async Task La_emision_recupera_su_confirmacion_sin_repetirse()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        await SembrarEvidenciaDeAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        var actor = new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector));
        Result? revocacion = null;
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            using var otraPeticion = AmbitoPeticionInbound.Abrir();
            await using var otro = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor);
            var emitida = await otro.CredencialesAcceso.AsNoTracking().SingleAsync();
            revocacion = await new OperacionesCredencial(otro, _lector.Id, usuario).RevocarAsync(emitida);
        }, cuando: c => c!.ChangeTracker.Entries<CredencialAcceso>().Any());

        await using var db = Contexto(_lector.Id, usuarioActual: usuario, actorAuditoria: actor, interceptor: perdida,
            conReintentos: true);
        var resultado = await new OperacionesCredencial(db, _lector.Id, usuario).EmitirAsync(_contratista.Id, _ana);

        perdida.IntercaladaTerminada.Should().BeTrue();
        revocacion!.EsExitoso.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        await using var lectura = Contexto(_lector.Id);
        var unica = (await lectura.CredencialesAcceso.ToListAsync()).Should().ContainSingle().Subject;
        unica.Id.Should().Be(resultado.Valor);
        unica.Estado.Should().Be(EstadoCredencialAcceso.Revocada);
    }

    private async Task SembrarEvidenciaDeAnaAsync()
    {
        await using (var siembra = Contexto(_lector.Id))
        {
            var tipo = new TipoDocumento("Formación de acceso", null, false, 0, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            siembra.TiposDocumento.Add(tipo);
            await siembra.SaveChangesAsync();
            siembra.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(_vigente.Id, _contratista.Id, _deTrabajador, _autorizacionM1), tipo.Id,
                new EvidenciaInbound.Sujeto(_ana, "Ana Pérez", "12345678Z"), _hoy.AddDays(-2), _hoy.AddDays(30), false, null,
                new EvidenciaInbound.ArchivoCopiado($"{_lector.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", new string('a', 64)),
                _usuarioLector, DateTime.UtcNow));
            await siembra.SaveChangesAsync();
        }
    }

    private async Task<CredencialAcceso> EmitirParaAnaAsync()
    {
        await SembrarEvidenciaDeAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var resultado = await new OperacionesCredencial(db, _lector.Id, usuario).EmitirAsync(_contratista.Id, _ana);
        resultado.EsExitoso.Should().BeTrue();
        var emitida = await db.CredencialesAcceso.AsNoTracking().SingleAsync();
        emitida.Id.Should().Be(resultado.Valor);
        emitida.Serie.Should().Be(1);
        emitida.Version.Should().NotBeEmpty();
        return emitida;
    }

    private sealed class OperacionesCredencial(
        CaeManagerDbContext db, Guid tenantId, CurrentUserServiceFalso usuario, IUnitOfWork? guardado = null)
    {
        private readonly CredencialAccesoRepository _repositorio = new(db);
        private readonly AlcanceDatosService _alcance = new(db, usuario,
            new TenantActualAmbiental { TenantId = tenantId }, new SesionPrivilegiadaAusente());
        private readonly AutorizacionInbound _autorizacion = new(usuario);

        public Task<Result<Guid>> EmitirAsync(Guid origen, Guid trabajador) =>
            new EmitirCredencialCommandHandler(_repositorio, db, db, _alcance, _alcance, usuario, db, db, TimeProvider.System, _autorizacion)
                .Handle(new(origen, trabajador), CancellationToken.None);

        public Task<CredencialesContratoDto?> ConsultarAsync(Guid contrato) =>
            new ObtenerCredencialesContratoAccesoQueryHandler(db, db, db, db, _repositorio, _alcance, _alcance, TimeProvider.System, _autorizacion)
                .Handle(new(contrato), CancellationToken.None);

        public Task<Result<int>> RegenerarAsync(CredencialAcceso inicial) =>
            new RegenerarCredencialCommandHandler(_repositorio, db, db, _alcance, _alcance, usuario, guardado ?? db, db, TimeProvider.System, _autorizacion)
                .Handle(new(inicial.Id, inicial.Version), CancellationToken.None);

        public Task<Result> RevocarPorFinAsync(CredencialAcceso inicial, Guid contratoId, CancellationToken ct) =>
            new RevocarCredencialCommandHandler(_repositorio, db, db, _alcance, _alcance, usuario, db, db, TimeProvider.System, _autorizacion)
                .Handle(new(inicial.Id, MotivoRevocacionCredencial.FinDeLaRelacion, inicial.Version) { ContratoFinalizadoId = contratoId }, ct);

        public Task<Result> RevocarAsync(CredencialAcceso inicial) =>
            new RevocarCredencialCommandHandler(_repositorio, db, db, _alcance, _alcance, usuario, guardado ?? db, db, TimeProvider.System, _autorizacion)
                .Handle(new(inicial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, inicial.Version), CancellationToken.None);
    }
}
