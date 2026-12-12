using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task Anadir_retirar_y_anular_respetan_el_Tenant_propietario()
    {
        var hoy = DiaDeNegocio.Hoy();
        var propia = new TenantActualAmbiental { TenantId = _propietario.Id };
        var ajena = new TenantActualAmbiental { TenantId = _ajeno.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var autorizacion = new AutorizacionInbound(usuario);
        var antes = await LeerAsync();
        Denegado(await AnadirAsync(_contratoAjeno, _segundaContratista, hoy, antes.VersionAjena));
        Denegado(await AnadirAsync(_contratoVigente, _contratistaAjena, hoy, antes.Version));
        await ComprobarSinCambiosAsync(antes);

        var retirada = await AnadirAsync(_contratoVigente, _segundaContratista, hoy.AddDays(-1), antes.Version);
        retirada.EsExitoso.Should().BeTrue(because: Motivo(retirada));
        await SalirAsync(retirada.Valor, anular: false);
        var anulada = await AnadirAsync(_contratoVigente, _segundaContratista, hoy.AddDays(1), (await LeerAsync()).Version);
        anulada.EsExitoso.Should().BeTrue(because: Motivo(anulada));
        await SalirAsync(anulada.Valor, anular: true);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var filas = await lectura.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == _contratoVigente).ToListAsync();
        filas.Should().HaveCount(3);
        filas.Single(p => p.Id == retirada.Valor).Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        filas.Single(p => p.Id == anulada.Valor).Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        var trazas = await lectura.RegistrosAuditoria.Where(r => r.EntidadTipo == nameof(ParticipacionContratoAcceso)).ToListAsync();
        foreach (var id in new[] { retirada.Valor, anulada.Valor })
            trazas.Where(r => r.EntidadId == id).Select(r => r.Accion).Should().BeEquivalentTo(["Creado", "Modificado"]);

        static string Motivo(Result resultado) => resultado.EsExitoso ? "ok" : $"{resultado.Error.Codigo}: {resultado.Error.Mensaje}";

        static void Denegado(Result resultado)
        {
            resultado.EsExitoso.Should().BeFalse();
            resultado.Error.Codigo.Should().Be(ContratoAccesoErrores.NoEncontrado.Codigo);
        }

        async Task<Result<Guid>> AnadirAsync(Guid contrato, Guid empresa, DateOnly fecha, Guid version)
        {
            await using var db = ContextoAuditado(propia, usuario, _administrador);
            await VerificarIdentidadAsync(db);
            var alcance = new AlcanceDatosService(db, usuario, propia, new SesionPrivilegiadaAusente());
            var alta = new AnadirParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(db), db, db, alcance, usuario, propia, db, autorizacion);
            return await alta.Handle(new(contrato, empresa, fecha, version), CancellationToken.None);
        }

        async Task SalirAsync(Guid id, bool anular)
        {
            var activa = await LeerAsync();
            activa.Filas.Should().ContainSingle(p => p.Id == id && p.EmpresaContratistaId == _segundaContratista
                && p.Estado == EstadoParticipacionContrato.Activa);
            // La misma participación y versión son válidas para su Tenant propietario inmediatamente después.
            Denegado(await EjecutarAsync(ajena, _administradorAjeno));
            await ComprobarSinCambiosAsync(activa);
            var propio = await EjecutarAsync(propia, _administrador);
            propio.EsExitoso.Should().BeTrue(because: Motivo(propio));

            async Task<Result> EjecutarAsync(TenantActualAmbiental tenant, Guid usuarioId)
            {
                var actor = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenant.TenantId, papel: PapelActivo.TenantDeOrigen);
                await using var db = ContextoAuditado(tenant, actor, usuarioId);
                await VerificarIdentidadAsync(db);
                var alcance = new AlcanceDatosService(db, actor, tenant, new SesionPrivilegiadaAusente());
                var permiso = new AutorizacionInbound(actor);
                var repositorio = new ContratoAccesoRepository(db);
                return anular
                    ? await new AnularParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso)
                        .Handle(new(_contratoVigente, id, activa.Version), CancellationToken.None)
                    : await new RetirarParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso)
                        .Handle(new(_contratoVigente, id, hoy, activa.Version), CancellationToken.None);
            }
        }

        static async Task VerificarIdentidadAsync(CaeManagerDbContext db) =>
            (await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        async Task ComprobarSinCambiosAsync(FotoParticipaciones antesDeDenegar)
        {
            // Entity.Equals solo compara la identidad. También importan el estado y las fechas.
            (await LeerAsync()).Should().BeEquivalentTo(antesDeDenegar, opciones =>
                opciones.ComparingByMembers<ParticipacionContratoAcceso>());
        }

        async Task<FotoParticipaciones> LeerAsync()
        {
            await using var db = Contexto(_propietario.Id, _administrador);
            await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
            return new(await db.ContratosAcceso.Where(c => c.Id == _contratoVigente).Select(c => c.Version).SingleAsync(),
                await db.ParticipacionesContratoAcceso.ToListAsync(),
                await otro.ContratosAcceso.Where(c => c.Id == _contratoAjeno).Select(c => c.Version).SingleAsync(),
                await otro.ParticipacionesContratoAcceso.ToListAsync(),
                await db.RegistrosAuditoria.Select(r => r.Id).ToListAsync(),
                await otro.RegistrosAuditoria.Select(r => r.Id).ToListAsync());
        }
    }

    private CaeManagerDbContext ContextoAuditado(TenantActualAmbiental tenant, CurrentUserServiceFalso usuario, Guid usuarioId)
    {
        // Auditoría debe añadir las trazas antes de que el interceptor de sellado les asigne el Tenant propietario.
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new AuditoriaInterceptor(new ActorParticipaciones(ActorAuditoria.Normal(usuarioId))),
                new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed record FotoParticipaciones(Guid Version, List<ParticipacionContratoAcceso> Filas,
        Guid VersionAjena, List<ParticipacionContratoAcceso> FilasAjenas, List<Guid> Auditoria, List<Guid> AuditoriaAjena);

    private sealed class ActorParticipaciones(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
