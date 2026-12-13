using System.Globalization;
using Bunit;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerResponsabilidadesDeGestorCae;
using FluentAssertions;
using RolesIdentidad = CaeManager.Infrastructure.Identity.Roles;

namespace CaeManager.Web.Tests;

public partial class UsuariosGen2Tests
{
    private readonly ResponsabilidadInboundFalsa _responsabilidad = new();
    private const string BotonResponsabilidad = "[data-responsabilidad] button";

    [Fact]
    public async Task Asignar_sin_otras_empresas_y_retirar_solo_tras_confirmar_actualiza_la_lista()
    {
        SembrarAdministradoraYGestor();
        _responsabilidad.ConOperacion(TenantDelArnes, BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        cut.Find(BotonResponsabilidad).TextContent.Trim().Should().Be("Asignar responsabilidad");
        await cut.Find(BotonResponsabilidad).ClickAsync(new());
        _mediador.Enviadas.OfType<AsignarResponsabilidadInboundCommand>().Should()
            .Equal(new AsignarResponsabilidadInboundCommand(AnderId, BeneficiarioNorte));
        cut.Find(BotonResponsabilidad).TextContent.Trim().Should().Be("Retirar responsabilidad");

        await cut.Find(BotonResponsabilidad).ClickAsync(new());
        var confirmacion = cut.FindAll("[role=dialog]").Single(d => d.QuerySelector("h2")!.TextContent.Trim() == "Retirar responsabilidad");
        confirmacion.TextContent.Should().Contain("Ander Beitia").And.Contain("Talleres Norte");
        await confirmacion.QuerySelectorAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new());
        _mediador.Enviadas.OfType<RetirarResponsabilidadInboundCommand>().Should().BeEmpty();

        await cut.Find(BotonResponsabilidad).ClickAsync(new());
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Retirar responsabilidad").ClickAsync(new());
        _mediador.Enviadas.OfType<RetirarResponsabilidadInboundCommand>().Should()
            .Equal(new RetirarResponsabilidadInboundCommand(AnderId, BeneficiarioNorte));
        cut.Find(BotonResponsabilidad).TextContent.Trim().Should().Be("Asignar responsabilidad");
        _mediador.Enviadas.OfType<AsignarCarteraGestorCaeCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Coordinador_CAE_no_ve_acciones_si_la_persona_ya_no_es_de_su_equipo(bool asignada)
    {
        SembrarEquipoYOtros();
        _responsabilidad.ConOperacion(TenantDelArnes, BeneficiarioNorte, "Talleres Norte");
        if (asignada)
            _responsabilidad.ConCartera(TenantDelArnes, BeneficiarioNorte, AnderId);
        var cut = Renderizar(actorId: CoordinadoraId, rolActor: RolesIdentidad.CoordinadorCae);
        _identidad.Cuentas[AnderId].CoordinadorUsuarioId = Guid.NewGuid();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        _mediador.Enviadas.OfType<ObtenerResponsabilidadesDeGestorCaeQuery>().Should().ContainSingle();
        cut.FindAll(BotonResponsabilidad).Should().BeEmpty();
        cut.Find("[role=dialog]").TextContent.Should().NotContain("Talleres Norte");
    }

    [Fact]
    public async Task Si_cambia_el_equipo_con_el_dialogo_abierto_el_comando_rechaza_y_desaparece_la_accion()
    {
        SembrarEquipoYOtros();
        _responsabilidad.ConOperacion(TenantDelArnes, BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar(actorId: CoordinadoraId, rolActor: RolesIdentidad.CoordinadorCae);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        _identidad.Cuentas[AnderId].CoordinadorUsuarioId = Guid.NewGuid();
        await cut.Find(BotonResponsabilidad).ClickAsync(new());

        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Contain("No encontramos a ese Gestor CAE");
        cut.FindAll(BotonResponsabilidad).Should().BeEmpty();
        _responsabilidad.TenantsAlEscribir.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_otra_persona_retira_la_ultima_responsabilidad_el_dialogo_vacio_conserva_el_rechazo()
    {
        SembrarAdministradoraYGestor();
        _responsabilidad.ConCartera(TenantDelArnes, BeneficiarioNorte, AnderId);
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        await cut.Find(BotonResponsabilidad).ClickAsync(new());

        await _responsabilidad.RetirarAsync(BeneficiarioNorte, TenantDelArnes, AnderId);
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Retirar responsabilidad").ClickAsync(new());

        cut.FindAll(BotonResponsabilidad).Should().BeEmpty();
        CasillasAsignarEmpresas(cut).Should().BeEmpty();
        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Contain("Ese Gestor CAE ya no lleva esa organización");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("Tu organización no gestiona ninguna empresa");
    }

    [Fact]
    public async Task Un_rechazo_se_traduce_al_catalan_y_se_relee_la_responsabilidad()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            SembrarAdministradoraYGestor();
            _responsabilidad.ConOperacion(TenantDelArnes, BeneficiarioNorte, "Talleres Norte");
            var cut = Renderizar();
            await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Assignar empreses");
            _responsabilidad.ConCartera(TenantDelArnes, BeneficiarioNorte, AnderId);

            await cut.Find(BotonResponsabilidad).ClickAsync(new());
            cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Contain("Aquest Gestor CAE ja s’encarrega");
            cut.Find(BotonResponsabilidad).TextContent.Trim().Should().Be("Retira la responsabilitat");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Doble_clic_envia_una_sola_asignacion_y_conserva_las_casillas_sin_guardar()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioSur, "Montajes del Sur");
        _responsabilidad.ConOperacion(TenantDelArnes, BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        await CasillasAsignarEmpresas(cut).Single().ChangeAsync(new() { Value = true });
        var continuar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var despachar = _mediador.Despachar!;
        _mediador.Despachar = async (peticion, ct) =>
        {
            if (peticion is AsignarResponsabilidadInboundCommand)
                await continuar.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return await despachar(peticion, ct);
        };

        var envio = cut.Find(BotonResponsabilidad).ClickAsync(new());
        try
        {
            cut.WaitForAssertion(() => cut.Find(BotonResponsabilidad).HasAttribute("disabled").Should().BeTrue());
            await cut.Find(BotonResponsabilidad).ClickAsync(new());
        }
        finally
        {
            continuar.SetResult();
            await envio;
        }

        _mediador.Enviadas.OfType<AsignarResponsabilidadInboundCommand>().Should().ContainSingle();
        CasillasAsignarEmpresas(cut).Single().HasAttribute("checked").Should().BeTrue();
    }
}
