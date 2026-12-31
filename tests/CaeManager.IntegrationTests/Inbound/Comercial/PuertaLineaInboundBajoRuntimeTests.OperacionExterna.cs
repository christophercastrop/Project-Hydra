using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Comercial;

public partial class PuertaLineaInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_por_Gestor_CAE_externo_sin_cartera_exige_que_la_operacion_siga_vigente_tras_esperar_al_Centro(
        bool retirarDuranteElAlta)
    {
        var gestor = Guid.NewGuid();
        var propia = new Empresa("Bodegas del Ebro S.L.", "B10380202");
        var contratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380194");
        var centro = new Centro(propia.Id, propia.Id, "Nave norte");
        var operacion = AsignacionOperacion.Externa(_tce.Id, _otro.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal,
            Desde, null, DateTime.UtcNow);
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);
        await using (var siembra = ContextoDeSiembra(_tce.Id))
        {
            siembra.Empresas.AddRange(propia, contratista);
            siembra.Centros.Add(centro);
            siembra.AsignacionesOperacion.Add(operacion);
            await siembra.SaveChangesAsync();
        }

        var servicios = PrepararAplicacionInbound(null).Services;
        servicios.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _tce.Id });
        servicios.AddSingleton<IClienteActivoSeleccionado>(new SeleccionDeOperacion(_tce.Id, operacion.Id));
        servicios.AddSingleton<AuthenticationStateProvider>(new SesionDeGestorExterno(gestor, _otro.Id));
        servicios.AddScoped<ICurrentUserService, CurrentUserService>();
        servicios.AddScoped<IActorAuditoria, ActorAuditoriaDesdeSesion>();
        await using var aplicacion = servicios.BuildServiceProvider(validateScopes: true);
        await using var ambito = aplicacion.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await db.Database.OpenConnectionAsync();
        (await db.Database.SqlQuery<bool>($"""
            SELECT COALESCE(session_user = 'cae_app_runtime' AND current_user = 'cae_app_runtime'
                AND public.app_ctx_valido()
                AND public.app_ctx_tenant_id() = {_tce.Id}
                AND public.app_ctx_tenant_origen_id() = {_otro.Id}
                AND public.app_ctx_usuario_id() = {gestor}, false) AS "Value"
            """).SingleAsync()).Should().BeTrue("el Gestor CAE opera desde otro Tenant con el rol restringido");
        var mediador = ambito.ServiceProvider.GetRequiredService<ISender>();
        var elegible = (await mediador.Send(new ObtenerCentrosParaAltaContratoAccesoQuery())).Should().ContainSingle().Subject;
        (elegible.Id, elegible.ClienteEmpresarialId).Should().Be((centro.Id, propia.Id));

        var alta = new CrearContratoAccesoCommand(propia.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy(), null, null,
            ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com");
        await using var cambio = ContextoDeSiembra(_tce.Id);
        await using var tx = await cambio.Database.BeginTransactionAsync();
        await new ContratoAccesoRepository(cambio).BloquearVigenciaDelCentroAsync(centro.Id, default);
        var pid = ((NpgsqlConnection)cambio.Database.GetDbConnection()).ProcessID;
        var creando = mediador.Send(alta);
        Result<Guid> resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, creando, "el alta debe esperar al Centro");
            if (retirarDuranteElAlta)
            {
                var vigente = await cambio.AsignacionesOperacion.SingleAsync(a => a.Id == operacion.Id);
                vigente.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
                await cambio.SaveChangesAsync();
            }
            await tx.CommitAsync();
        }
        finally
        {
            if (cambio.Database.CurrentTransaction is not null)
                await tx.RollbackAsync();
            resultado = await creando;
        }

        await using var lectura = ContextoDeSiembra(_tce.Id);
        var contratos = await lectura.ContratosAcceso.IgnoreQueryFilters().ToListAsync();
        var altas = await lectura.RegistrosAuditoria.IgnoreQueryFilters()
            .Where(r => r.EntidadTipo == nameof(ContratoAcceso) && r.Accion == "Creado").ToListAsync();
        if (retirarDuranteElAlta)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Should().Be(ContratoAccesoErrores.CentroNoEncontrado);
            contratos.Should().BeEmpty();
            altas.Should().BeEmpty();
        }
        else
        {
            resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
            var creado = contratos.Should().ContainSingle().Which;
            (creado.Id, creado.TenantId, creado.CentroId).Should().Be((resultado.Valor, _tce.Id, centro.Id));
            var altaAuditada = altas.Should().ContainSingle().Which;
            (altaAuditada.TenantId, altaAuditada.EntidadId).Should().Be((_tce.Id, creado.Id));
            altaAuditada.ActorRealUsuarioId.Should().Be(gestor);
            altaAuditada.ViaAcceso.Should().Be(TipoViaAccesoAuditoria.OperacionDelegada);
            altaAuditada.ViaAccesoId.Should().Be(operacion.Id);
        }
    }

    private sealed class SeleccionDeOperacion(Guid propietario, Guid operacion) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => propietario;
        public Guid? AsignacionOperacionIdSeleccionada => operacion;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class SesionDeGestorExterno(Guid gestor, Guid origen) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identidad = new ClaimsIdentity("Prueba");
            identidad.AddClaim(new Claim(ClaimTypes.NameIdentifier, gestor.ToString()));
            identidad.AddClaim(new Claim(ClaimTypes.Role, Roles.GestorCae));
            identidad.AddClaim(new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, origen.ToString()));
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identidad)));
        }
    }
}
