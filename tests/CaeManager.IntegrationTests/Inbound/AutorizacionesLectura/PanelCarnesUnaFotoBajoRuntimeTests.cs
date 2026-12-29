using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Application.Plataforma;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    private ObtenerCredencialesContratoAccesoQueryHandler Panel(CaeManagerDbContext db, CurrentUserServiceFalso usuario, Func<Task>? tras, Guid? tenant = null, Func<Task>? antes = null)
    {
        var alcance = new AlcanceDatosService(db, usuario, new TenantActualAmbiental { TenantId = tenant ?? _lector.Id }, new SesionPrivilegiadaAusente());
        return new(db, db, db, db, new ConPausa(new CredencialAccesoRepository(db), tras, antes), alcance, alcance, TimeProvider.System, new AutorizacionInbound(usuario));
    }

    [Fact]
    public async Task Retirar_la_participacion_a_media_lectura_del_panel_no_mezcla_dos_momentos()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        await EmitirParaAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var antes = (await Panel(db, usuario, null).Handle(new(_vigente.Id), default))!.Trabajadores.Single();
        var durante = (await Panel(db, usuario, async () =>
        {
            await using var otra = Contexto(_lector.Id);
            (await otra.Set<ParticipacionContratoAcceso>().Where(p => p.ContratoAccesoId == _vigente.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Estado, EstadoParticipacionContrato.Retirada).SetProperty(p => p.FechaRetirada, _hoy)
                .SetProperty(p => p.RetiradaPorUsuarioId, _usuarioLector).SetProperty(p => p.RetiradaEnUtc, DateTime.UtcNow))).Should().BeGreaterThan(0);
        }).Handle(new(_vigente.Id), default))!.Trabajadores.Single();
        var despues = (await Panel(db, usuario, null).Handle(new(_vigente.Id), default))!.Trabajadores.Single();

        antes.PuedeRegenerar.Should().BeTrue();
        durante.Should().Be(antes, "una sola foto");
        (despues.Credencial!.Estado, despues.PuedeRegenerar, despues.PuedeRevocar, despues.AccesoHoy).Should().Be((EstadoCredencialAcceso.Emitida, false, true, null));
    }

    [Fact]
    public async Task Un_corte_a_media_lectura_del_panel_la_repite_entera_y_ensena_la_revocacion()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        var inicial = await EmitirParaAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario, conReintentos: true);
        var veces = 0;
        var fila = (await Panel(db, usuario, async () =>
        {
            if (++veces > 1) return;
            await using var otra = Contexto(_lector.Id, usuarioActual: usuario);
            (await new OperacionesCredencial(otra, _lector.Id, usuario).RevocarAsync(inicial)).EsExitoso.Should().BeTrue();
            throw new Npgsql.NpgsqlException("corte", new IOException("corte"));
        }).Handle(new(_vigente.Id), default))!.Trabajadores.Single();

        veces.Should().Be(2);
        (fila.Credencial!.Estado, fila.PuedeEmitir, fila.PuedeRegenerar, fila.PuedeRevocar).Should().Be((EstadoCredencialAcceso.Revocada, true, false, false));
        db.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task Desde_otro_Tenant_el_panel_no_ensena_el_contrato_ni_el_carne()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        await EmitirParaAnaAsync();
        var ajeno = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, _contratista.Id, porOperacion: true, papel: Application.Common.PapelActivo.Inbound);
        await using var db = Contexto(_contratista.Id, usuarioActual: ajeno);
        (await Panel(db, ajeno, null, _contratista.Id).Handle(new(_vigente.Id), default)).Should().BeNull();
        (await db.CredencialesAcceso.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Revocar_a_media_lectura_del_panel_no_cambia_lo_que_esa_lectura_ensena()
    {
        using var peticion = AmbitoPeticionInbound.Abrir();
        var emitida = await EmitirParaAnaAsync();
        var usuario = GestorInbound(_usuarioLector);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var veces = 0;
        // La revocación llega entre la lectura del contrato y la de los carnés.
        var durante = (await Panel(db, usuario, null, antes: async () =>
        {
            veces++;
            await using var otra = Contexto(_lector.Id, usuarioActual: usuario);
            (await new OperacionesCredencial(otra, _lector.Id, usuario).RevocarAsync(emitida)).EsExitoso.Should().BeTrue();
        }).Handle(new(_vigente.Id), default))!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);

        veces.Should().Be(1);
        (durante.Credencial!.Estado, durante.PuedeRevocar, durante.PuedeEmitir).Should().Be((EstadoCredencialAcceso.Emitida, true, false));
        db.Database.CurrentTransaction.Should().BeNull();
        var despues = (await Panel(db, usuario, null).Handle(new(_vigente.Id), default))!.Trabajadores.Single(t => t.TrabajadorOrigenId == _ana);
        (despues.Credencial!.Estado, despues.PuedeRevocar, despues.PuedeEmitir).Should().Be((EstadoCredencialAcceso.Revocada, false, true));
    }

    private sealed class ConPausa(ICredencialAccesoRepository r, Func<Task>? tras, Func<Task>? antes) : ICredencialAccesoRepository
    {
        public Task<Result<T>> ConVigenciaBloqueadaAsync<T>(Guid a, Guid b, Guid c, bool d, Func<Guid?, IReadOnlyCollection<Guid>, CancellationToken, Task<Result<T>>> o, CancellationToken ct) => r.ConVigenciaBloqueadaAsync(a, b, c, d, o, ct);
        public Task<DateOnly> DiaDeLaTransaccionAsync(CancellationToken ct) => r.DiaDeLaTransaccionAsync(ct);
        public Task<CredencialAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken ct = default) => r.ObtenerPorIdAsync(id, ct);
        public Task<CredencialAcceso?> ObtenerParaComprobarAsync(Guid id, CancellationToken ct = default) => r.ObtenerParaComprobarAsync(id, ct);
        public Task<CredencialAcceso?> ObtenerEmitidaDelTrabajadorAsync(Guid a, Guid b, CancellationToken ct = default) => r.ObtenerEmitidaDelTrabajadorAsync(a, b, ct);
        public Task<int?> ObtenerUltimaSerieDelTrabajadorAsync(Guid a, Guid b, CancellationToken ct = default) => r.ObtenerUltimaSerieDelTrabajadorAsync(a, b, ct);
        public async Task<IReadOnlyList<CredencialAcceso>> ListarDeLosTrabajadoresAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        {
            if (antes is not null) await antes();
            var x = await r.ListarDeLosTrabajadoresAsync(ids, ct);
            if (tras is not null) await tras();
            return x;
        }
        public void Agregar(CredencialAcceso c) => r.Agregar(c);
    }
}
