using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

public partial class RegistrarAccesoBajoRuntimeTests
{
    [Fact]
    public async Task C5_solo_propone_en_el_Tenant_del_suceso_y_no_reactiva_la_cola_al_volver_a_encender()
    {
        await SembrarEntradaAsync();
        await using var contexto = Contexto(_tceX.Id, _gestor);
        var zona = new ZonaTrabajoCentro(_asignado.CentroId, "Acceso al muelle", _gestor, DateTime.UtcNow);
        contexto.Add(zona);
        await contexto.SaveChangesAsync();

        var registro = new ServiceCollection();
        registro.AddSingleton(TimeProvider.System);
        registro.AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaParaConciliacion());
        registro.AddScoped(_ => Contexto(AmbitoTenantExplicito.TenantIdActual!.Value, sistema: true));
        registro.AddScoped<ITransaccionDeComando>(sp => new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()));
        registro.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
        registro.AgregarAvisosSucesoInbound();
        await using var servicios = registro.BuildServiceProvider();
        var despachador = new DespachadorBandejaSalida(servicios.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<DespachadorBandejaSalida>.Instance);
        var usuario = new CurrentUserServiceFalso(_gestor, Roles.GestorCae, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        var sucesos = new SucesosPreventivosCentro(contexto, new BandejaSalidaEventos(contexto, TimeProvider.System));
        var comando = new GestionarSucesoCentroCommandHandler(new AutorizacionInbound(usuario),
            new MatricesConcurrenciaCentro(contexto), new PlanificacionCentro(contexto), sucesos,
            contexto, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _tceX.Id },
            usuario, new Mediator(servicios), new TransaccionDeComando(contexto), TimeProvider.System);
        var hora = DateTime.UtcNow.AddMinutes(-1);
        hora = hora.AddTicks(-(hora.Ticks % 10));

        async Task<Guid> Alta(TipoSucesoPreventivo tipo)
        {
            var alta = new RegistrarSuceso(zona.Id, tipo, hora, "Texto privado del suceso");
            return (await comando.Handle(new(zona.CentroId, alta), default)).Valor;
        }

        async Task Cambiar(ModoCadena modo)
        {
            await using var db = Contexto(_tceX.Id);
            var config = await db.ConfiguracionesInboundTenant.Include(c => c.Historial).SingleOrDefaultAsync();
            if (config is null)
            {
                config = ConfiguracionInboundTenant.PorOmision();
                db.Add(config);
            }
            config.CambiarModo(CadenaInbound.AccidenteOParalizacion, modo, _gestor, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        await Alta(TipoSucesoPreventivo.Accidente);
        await Cambiar(ModoCadena.SoloProponer);
        var incidente = await Alta(TipoSucesoPreventivo.Incidente);
        (await contexto.EventosBandejaSalida.AnyAsync(e => e.Tipo == AvisoSucesoSolicitado.TipoEstable)).Should().BeFalse();
        var accidente = await Alta(TipoSucesoPreventivo.Accidente);
        var evento = await contexto.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Tipo == AvisoSucesoSolicitado.TipoEstable);
        evento.AgregadoId.Should().Be(accidente);
        evento.Payload.Should().NotContain("Texto privado").And.NotContain(_trabajador.ToString())
            .And.NotContain(_asignado.EmpresaContratistaId.ToString());

        (await despachador.DespacharTenantAsync(_tecT.Id, default)).Should().Be(0);
        (await despachador.DespacharTenantAsync(_tceX.Id, default)).Should().BeGreaterThan(0);
        (await sucesos.PropuestasVigentesAsync([accidente], default)).Should().ContainSingle()
            .Which.Motivo.Should().Be(MotivoAvisoSuceso.Accidente);
        (await despachador.DespacharTenantAsync(_tceX.Id, default)).Should().Be(0);
        await using (var ajeno = Contexto(_tecT.Id, _portero))
            (await ajeno.Set<PropuestaAvisoSuceso>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();

        var version = (await contexto.Set<SucesoPreventivoCentro>().AsNoTracking().SingleAsync(s => s.Id == incidente)).Version;
        (await comando.Handle(new(zona.CentroId, new ParalizarZona(incidente, version)), default)).EsExitoso.Should().BeTrue();
        await Cambiar(ModoCadena.Apagada);
        (await sucesos.PropuestasVigentesAsync([accidente], default)).Should().BeEmpty();
        await Cambiar(ModoCadena.Activa);
        (await despachador.DespacharTenantAsync(_tceX.Id, default)).Should().BeGreaterThan(0);
        (await sucesos.PropuestasVigentesAsync([accidente, incidente], default)).Should().BeEmpty();
        var ultima = await Alta(TipoSucesoPreventivo.Paralizacion);
        await despachador.DespacharTenantAsync(_tceX.Id, default);
        var directa = (await sucesos.PropuestasVigentesAsync([ultima], default)).Should().ContainSingle().Which;
        directa.Motivo.Should().Be(MotivoAvisoSuceso.Paralizacion);
        directa.CortePresenciasEnUtc.Should().Be(hora);
        (await contexto.Set<PropuestaAvisoSuceso>().CountAsync()).Should().Be(2);

        var inicio = hora;
        hora = hora.AddHours(-1);
        var anterior = await Alta(TipoSucesoPreventivo.Incidente);
        hora = inicio;
        var posterior = await Alta(TipoSucesoPreventivo.Incidente);

        async Task<SucesoPreventivoCentro> Paralizar(Guid id)
        {
            var tabla = contexto.Set<SucesoPreventivoCentro>().AsNoTracking();
            var previo = await tabla.SingleAsync(s => s.Id == id);
            (await comando.Handle(new(zona.CentroId, new ParalizarZona(id, previo.Version)), default)).EsExitoso.Should().BeTrue();
            return await tabla.SingleAsync(s => s.Id == id);
        }

        var trasLaEntrada = await Paralizar(anterior);
        trasLaEntrada.EmpresasPresentesCentro.Should().BeEmpty();
        trasLaEntrada.EmpresasAlParalizar.Should().Equal(_asignado.EmpresaContratistaId);
        await using (var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            (await Salida(puesto, _asignado.CentroId, Guid.NewGuid())).EsExitoso.Should().BeTrue();
        var trasLaSalida = await Paralizar(posterior);
        trasLaSalida.EmpresasPresentesCentro.Should().Equal(_asignado.EmpresaContratistaId);
        trasLaSalida.EmpresasAlParalizar.Should().BeEmpty();
        (await despachador.DespacharTenantAsync(_tceX.Id, default)).Should().Be(1);
        var pendiente = (await sucesos.PropuestasVigentesAsync([anterior, posterior], default)).Should().ContainSingle().Which;
        pendiente.SucesoId.Should().Be(anterior);
        pendiente.CortePresenciasEnUtc.Should().Be(trasLaEntrada.ParalizadaEnUtc!.Value);
        pendiente.EmpresasDestinatarias.Should().Equal(_asignado.EmpresaContratistaId);
    }
}
