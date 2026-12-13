using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Inicio.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Features.Inbound.Validacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    [Theory]
    [InlineData("es-ES", PapelActivo.Inbound, "Tu trabajo de hoy", "Por validar", "Empezar a validar")]
    [InlineData("ca-ES", PapelActivo.TenantDeOrigen, "La teva feina d’avui", "Per validar", "Començar a validar")]
    public void El_Gestor_CAE_del_Tenant_TCE_abre_el_primer_documento_solo_al_pulsar(
        string cultura, PapelActivo papel, string titulo, string porValidar, string empezar)
    {
        var mediador = PrepararInicioInbound(papel: papel);
        var primero = DocumentoPendiente("Acreditación");
        var segundo = DocumentoPendiente("Formación");
        mediador.ColaInbound.AddRange([segundo, primero]);

        var cut = Renderizar(mediador, cultura: cultura);

        var bloque = cut.FindComponent<TrabajoDeHoy>();
        bloque.Find("h2").TextContent.Should().Be(titulo);
        bloque.Find("a[href='/inbound/validacion']").TextContent.Trim().Should().Be(porValidar);
        bloque.Find("button").TextContent.Trim().Should().Be(empezar);
        bloque.Find("[role=status]").TextContent.Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();

        bloque.Find("button").Click();

        mediador.OperacionesValidacion.Should().Equal(typeof(MaterializarVeredictosInboundCommand), typeof(ObtenerColaValidacionInboundQuery));
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().Equal(IdFila(primero), IdFila(segundo));
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdFila(primero)}");
    }

    [Theory]
    [InlineData(false, true, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, false, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.Consulta, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.Outbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.OperacionQueYaNoAutoriza)]
    public void Sin_linea_validacion_habilitada_o_capacidad_no_hay_accesos_ni_lecturas(
        bool vigente, bool habilitada, string rol, PapelActivo papel)
    {
        var mediador = PrepararInicioInbound(rol, papel, new LineaDePrueba { Vigente = vigente }, habilitada);

        var cut = Renderizar(mediador, rol: rol);

        cut.FindComponent<TrabajoDeHoy>().Markup.Trim().Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_aviso_del_Tenant_TEC_se_conserva_y_solo_hay_bloque_si_tambien_es_Tenant_TCE(bool vigente)
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Vigente = vigente }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        DialogosDelAviso(cut).Should().ContainSingle();
        cut.FindComponent<TrabajoDeHoy>().FindAll("button").Should().HaveCount(vigente ? 1 : 0);
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Un_fallo_del_bloque_deja_visibles_el_Inicio_y_el_aviso()
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Falla = true }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        cut.WaitForAssertion(() => cut.FindAll("[data-limite-errores]").Should().ContainSingle());
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        DialogosDelAviso(cut).Should().ContainSingle();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Si_la_linea_caduca_antes_del_clic_no_se_materializa_ni_se_consulta()
    {
        var linea = new LineaDePrueba();
        var mediador = PrepararInicioInbound(linea: linea);
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        linea.Vigente = false;
        bloque.Find("button").Click();

        bloque.FindAll("button").Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Solo_se_anuncia_la_cola_vacia_tras_comprobarla_y_se_puede_volver_a_abrir()
    {
        var mediador = PrepararInicioInbound();
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();
        bloque.Find("[role=status]").TextContent.Should().BeEmpty();

        bloque.Find("button").Click();

        bloque.Find("[role=status]").TextContent.Should().Be("No te queda nada por validar");
        bloque.Find("button").HasAttribute("disabled").Should().BeFalse();
        Services.GetRequiredService<NavigationManager>().Uri.Should().Be(Services.GetRequiredService<NavigationManager>().BaseUri);
    }

    private MediadorDeInicio PrepararInicioInbound(string rol = Roles.GestorCae, PapelActivo papel = PapelActivo.Inbound,
        LineaDePrueba? linea = null, bool habilitada = true, bool aviso = false)
    {
        var mediador = new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } };
        InboundServicios.Registrar(Services);
        Services.AddLogging();
        Services.AddSingleton<IAlertaOperativa>(new AlertaMudaDeInicio());
        Services.AddSingleton<IAvisoContratoTenantTec>(aviso ? new AvisosDePrueba(AvisoPendiente()) : new AvisosDePrueba());
        Services.AddSingleton<ILineaInboundVigente>(linea ?? new LineaDePrueba());
        Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(new UsuarioInbound(rol, papel)));
        Services.AddSingleton(Options.Create(new OpcionesValidacionInbound { Habilitado = habilitada }));
        Services.AddSingleton<ISender>(mediador);
        Services.AddScoped<IServicioValidacionInbound, ServicioValidacionInboundConBackend>();
        Services.AddScoped<ColaEnCursoValidacion>();
        return mediador;
    }

    private static DocumentoPendienteInboundDto DocumentoPendiente(string requisito) =>
        new(Guid.NewGuid(), Guid.NewGuid(), requisito, Guid.NewGuid(), Guid.NewGuid(), "Ana Pérez", "12345678Z",
            "Montajes Moncayo S.L.", "B12345674", "Planta Norte", new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
            EstadoVigenciaDocumento.VenceEnFecha, SoloConclusionAptitud: false, SubidoPorQuienValida: false);

    private static Guid IdFila(DocumentoPendienteInboundDto documento) =>
        ServicioValidacionInboundConBackend.IdDeFila(documento.ContratoAccesoId, documento.DocumentoOrigenId);

    private sealed class LineaDePrueba : ILineaInboundVigente
    {
        public bool Vigente { get; set; } = true;
        public bool Falla { get; init; }

        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) =>
            Falla ? throw new InvalidOperationException("Fallo de la línea Inbound") : Task.FromResult(Vigente);
    }

    private sealed class UsuarioInbound(string rol, PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}
