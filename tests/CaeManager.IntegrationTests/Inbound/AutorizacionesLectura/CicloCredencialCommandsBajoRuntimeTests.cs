using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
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

    private async Task<CredencialAcceso> EmitirParaAnaAsync()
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

        public Task<Result> RevocarAsync(CredencialAcceso inicial) =>
            new RevocarCredencialCommandHandler(_repositorio, db, db, _alcance, _alcance, usuario, guardado ?? db, db, TimeProvider.System,
                _autorizacion, new BandejaSalidaEventos(db, TimeProvider.System))
                .Handle(new(inicial.Id, MotivoRevocacionCredencial.PerdidaOExtravio, inicial.Version), CancellationToken.None);
    }
}
