using System.Globalization;
using System.Reflection;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

public class RequisitosDeAltaTests : BunitContext
{
    public class Visibilidad : DispatchProxy
    {
        public bool TenantEntero { get; set; }
        public Task<bool>? Comprobacion { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IAlcanceDatosService.AlcanzaElTenantEnteroAsync)
                ? Comprobacion ?? Task.FromResult(TenantEntero)
                : throw new NotSupportedException(targetMethod?.Name);
    }

    internal static void Registrar(BunitContext contexto, bool tenantEntero = true)
    {
        var visibilidad = DispatchProxy.Create<IAlcanceDatosService, Visibilidad>();
        ((Visibilidad)visibilidad).TenantEntero = tenantEntero;
        contexto.Services.AddSingleton(visibilidad);
        contexto.Services.AddScoped<PuertaAccesoDatos>();
        contexto.Services.AddSingleton<ITenantActual>(new SeleccionEmpresaGestionadaDePrueba(Guid.NewGuid()));
        contexto.Services.AddSingleton(Doble.De<ICurrentUserService>(PapelActivo.TenantDeOrigen));
        contexto.Services.AddSingleton(Doble.De<ICriterioDeOutbound>(true));
        contexto.Services.AddSingleton(Doble.De<IOutboundCerradoTenantTec>(false));
    }

    [Theory]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, false, true, true, true)]
    public void La_oferta_se_recalcula_al_cambiar_de_requisito_con_el_mismo_rol(
        bool soloInbound, bool tecCerrado, bool subcontrata, bool centro, bool clienteEmpresarial)
    {
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.Administrador);
        Registrar(this);
        Services.AddSingleton(Doble.De<ICriterioDeOutbound>(!soloInbound));
        Services.AddSingleton(Doble.De<IOutboundCerradoTenantTec>(tecCerrado));

        var cut = Render<AvisoRequisitoAlta>(p => p.Add(c => c.Requisito, AvisoRequisitoAlta.Falta.Empresa)
            .Add(c => c.Motivo, "Cada Trabajador pertenece a una Empresa."));
        cut.Find("a").GetAttribute("href").Should().Be("/empresas?accion=crear");

        ComprobarEnlace(AvisoRequisitoAlta.Falta.Subcontrata, subcontrata);
        ComprobarEnlace(AvisoRequisitoAlta.Falta.Centro, centro);
        ComprobarEnlace(AvisoRequisitoAlta.Falta.ClienteEmpresarial, clienteEmpresarial);
        ComprobarEnlace(AvisoRequisitoAlta.Falta.CentroDelCliente, centro);
        ComprobarEnlace(AvisoRequisitoAlta.Falta.Empresa, true);

        void ComprobarEnlace(AvisoRequisitoAlta.Falta requisito, bool permitido)
        {
            cut.Render(p => p.Add(c => c.Requisito, requisito).Add(c => c.Motivo, "Requisito de alta"));
            cut.FindAll("a").Should().HaveCount(permitido ? 1 : 0);
            if (!permitido) cut.Find("[role=status]").TextContent.Should().Contain("Coordinador CAE");
        }
    }

    [Theory]
    [InlineData(Roles.Consulta, true, "es-ES", "No tienes ningún Centro disponible")]
    [InlineData(Roles.GestorCae, false, "es-ES", "No tienes ningún Centro disponible")]
    [InlineData(Roles.GestorCae, false, "ca-ES", "No tens cap Centre disponible")]
    public void Sin_escritura_o_con_cartera_parcial_solo_pide_ayuda(string rol, bool tenantEntero, string cultura, string frase)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        Services.AddLocalization();
        this.ConRolDeEscritura(rol);
        Registrar(this, tenantEntero);

        var cut = Render<AvisoRequisitoAlta>(p => p.Add(c => c.Requisito, AvisoRequisitoAlta.Falta.Centro)
            .Add(c => c.Motivo, "Cada visita es a un Centro."));

        cut.Find("[role=status]").TextContent.Should().Contain(frase).And.Contain("Coordinador CAE").And.NotContain("Crear");
        cut.FindAll("a").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_la_comprobacion_de_visibilidad_se_pide_ayuda_sin_ofrecer_el_alta()
    {
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Registrar(this);
        var pendiente = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visibilidad = (Visibilidad)Services.GetRequiredService<IAlcanceDatosService>();
        visibilidad.Comprobacion = pendiente.Task;

        var cut = Render<AvisoRequisitoAlta>(p => p.Add(c => c.Requisito, AvisoRequisitoAlta.Falta.Empresa)
            .Add(c => c.Motivo, "Cada vehículo pertenece a una Empresa."));
        cut.FindAll(".aviso-requisito, a").Should().BeEmpty();

        await cut.InvokeAsync(() => pendiente.SetException(new InvalidOperationException("Sin conexión")));
        cut.WaitForAssertion(() =>
        {
            cut.Find("[role=status]").TextContent.Should().Contain("No tienes ninguna Empresa disponible");
            cut.FindAll("a").Should().BeEmpty();
        });
    }

    internal static void Comprobar<T>(IRenderedComponent<T> cut, string? ruta, string boton = "Guardar")
        where T : IComponent
    {
        var guardar = cut.FindAll(".drawer-panel button").Single(b => b.TextContent.Trim() == boton);
        guardar.HasAttribute("disabled").Should().Be(ruta is not null);
        if (ruta is null)
        {
            cut.FindAll(".aviso-requisito").Should().BeEmpty();
            return;
        }

        cut.Find(".aviso-requisito a").GetAttribute("href").Should().Be(ruta);
        cut.Find(".aviso-requisito").TextContent.Should().Contain("Antes necesitas");
    }

    internal static async Task ComprobarFalloAsync<T, TLista>(BunitContext contexto, IRenderedComponent<T> cut,
        string accion, TaskCompletionSource<TLista> espera) where T : IComponent
    {
        var abrir = cut.FindAll("button").First(b => b.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() =>
        {
            cut.FindAll(".aviso-requisito").Should().BeEmpty();
            espera.SetException(new InvalidOperationException("Selector no disponible"));
        });
        await abrir;
        cut.FindAll(".aviso-requisito, .drawer-panel").Should().BeEmpty();
        contexto.Services.GetRequiredService<ToastService>().Mensajes.Should()
            .Contain(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("opciones del formulario"));
    }
}

public partial class TrabajadoresListaGen2Tests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_alta_solo_bloquea_el_tipo_de_empleador_sin_opciones(bool empresa, bool subcontrata)
    {
        RequisitosDeAltaTests.Registrar(this);
        var mediador = new MediatorFalso();
        if (!empresa) mediador.Empresas.Clear();
        if (!subcontrata) mediador.Subcontratas.Clear();
        var cut = Renderizar(mediador);
        await AbrirAltaAsync(cut);

        const string guardar = "Guardar y terminar";
        RequisitosDeAltaTests.Comprobar(cut, empresa || subcontrata ? null : "/empresas?accion=crear", guardar);
        await cut.FindAll("input[name=tipo-empleador]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        RequisitosDeAltaTests.Comprobar(cut, subcontrata ? null : "/subcontratas?accion=crear", guardar);
        await cut.FindAll("input[name=tipo-empleador]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        RequisitosDeAltaTests.Comprobar(cut, empresa ? null : "/empresas?accion=crear", guardar);
    }

    [Fact]
    public async Task Con_Empresa_fija_el_alta_no_muestra_aviso()
    {
        var mediador = new MediatorFalso { Perfil = PerfilVocabularioTenant.ClienteDirecto };
        mediador.Empresas.RemoveAt(1);
        var cut = Renderizar(mediador);
        await AbrirAltaAsync(cut);
        cut.Find(".drawer-panel .campo-info").TextContent.Should().Contain("Montajes Ebro");
        RequisitosDeAltaTests.Comprobar(cut, null, "Guardar y terminar");
    }

    [Fact]
    public async Task Un_selector_de_Empresas_pendiente_o_fallido_no_pide_crear_una()
    {
        var mediador = new MediatorFalso();
        var cut = Renderizar(mediador);
        var espera = new TaskCompletionSource<object>();
        mediador.Retener = q => q is ObtenerEmpresasParaSelectorQuery ? espera.Task : null;
        await RequisitosDeAltaTests.ComprobarFalloAsync(this, cut, "+ Nuevo trabajador", espera);
    }
}

public partial class VehiculosVacioPorFiltroTests
{
    [Fact]
    public async Task Si_falla_el_filtro_inicial_el_alta_reintenta_y_muestra_la_Empresa_fija()
    {
        _empresasIniciales = Task.FromException<object>(new InvalidOperationException("Sin conexión"));
        var (cut, mediador) = RenderizarConMediador();
        Services.GetRequiredService<ToastService>().Mensajes.Should()
            .Contain(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("filtro de Empresa"));
        cut.FindAll(".aviso-requisito").Should().BeEmpty();

        mediador.EmpresasPendientes = null;
        mediador.Perfil = PerfilVocabularioTenant.ClienteDirecto;
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());
        cut.Find(".drawer-panel .campo-info").TextContent.Should().Contain("Montajes Ebro");
        RequisitosDeAltaTests.Comprobar(cut, null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_vehiculo_puede_usar_cualquiera_de_los_dos_tipos_disponibles(bool empresa, bool subcontrata)
    {
        RequisitosDeAltaTests.Registrar(this);
        var (cut, mediador) = RenderizarConMediador();
        mediador.SinEmpresas = !empresa;
        mediador.SinSubcontratas = !subcontrata;
        mediador.Perfil = PerfilVocabularioTenant.ClienteDirecto;
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nuevo vehículo").ClickAsync(new MouseEventArgs());

        RequisitosDeAltaTests.Comprobar(cut, empresa || subcontrata ? null : "/empresas?accion=crear");
        if (empresa) cut.Find(".drawer-panel .campo-info").TextContent.Should().Contain("Montajes Ebro");
        await cut.FindAll("input[name=tipo-empleador]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        RequisitosDeAltaTests.Comprobar(cut, subcontrata ? null : "/subcontratas?accion=crear");
        await cut.FindAll("input[name=tipo-empleador]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        RequisitosDeAltaTests.Comprobar(cut, empresa ? null : "/empresas?accion=crear");
    }

    [Fact]
    public async Task No_se_confunde_el_fallo_del_selector_del_vehiculo_con_una_lista_vacia()
    {
        var (cut, mediador) = RenderizarConMediador();
        var espera = new TaskCompletionSource<object>();
        mediador.EmpresasPendientes = espera.Task;
        await RequisitosDeAltaTests.ComprobarFalloAsync(this, cut, "+ Nuevo vehículo", espera);
    }
}

public partial class VisitasGen2Tests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_Visita_necesita_un_Centro_disponible(bool conCentro)
    {
        RequisitosDeAltaTests.Registrar(this);
        var cut = await AbrirNuevaVisitaAsync(conCentro ? MediatorConCentros() : new MediatorVisitas());
        RequisitosDeAltaTests.Comprobar(cut, conCentro ? null : "/centros?accion=crear");
    }

    [Fact]
    public async Task No_se_confunde_el_fallo_del_selector_de_Visitas_con_una_lista_vacia()
    {
        var mediador = new MediatorVisitas();
        var cut = Renderizar(mediador);
        var espera = new TaskCompletionSource<IReadOnlyList<CentroSelectorDto>>();
        mediador.CentrosPendientes = espera.Task;
        await RequisitosDeAltaTests.ComprobarFalloAsync(this, cut, "+ Nueva visita", espera);
    }
}

public partial class IncidenciasGen2Tests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_Incidencia_necesita_un_Centro_disponible(bool conCentro)
    {
        RequisitosDeAltaTests.Registrar(this);
        var mediador = new MediadorControlado();
        if (conCentro) mediador.CentrosSelector = [new(Guid.NewGuid(), "Norte", "Ebro", "Montajes")];
        var cut = Renderizar(mediador);
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "+ Nueva incidencia").ClickAsync(new MouseEventArgs());
        RequisitosDeAltaTests.Comprobar(cut, conCentro ? null : "/centros?accion=crear");
    }

    [Fact]
    public async Task No_se_confunde_el_fallo_del_selector_de_Incidencias_con_una_lista_vacia()
    {
        var mediador = new MediadorControlado();
        var cut = Renderizar(mediador);
        var espera = new TaskCompletionSource<IReadOnlyList<CentroSelectorDto>>();
        mediador.CentrosPendientes = espera.Task;
        await RequisitosDeAltaTests.ComprobarFalloAsync(this, cut, "+ Nueva incidencia", espera);
    }
}

public partial class ProyectosGen2Tests
{
    [Fact]
    public async Task Sin_Cliente_empresarial_el_proyecto_ofrece_crearlo()
    {
        RequisitosDeAltaTests.Registrar(this);
        _mediator.Retener(q => q is ObtenerClientesParaSelectorQuery).SetResult(Array.Empty<ClienteSelectorDto>());
        var cut = Renderizar();
        await PulsarNuevoProyectoAsync(cut);
        RequisitosDeAltaTests.Comprobar(cut, "/clientes?accion=crear", "Crear proyecto");
    }

    [Fact]
    public async Task El_aviso_de_Centro_del_proyecto_sigue_al_Cliente_empresarial_elegido()
    {
        RequisitosDeAltaTests.Registrar(this);
        _mediator.CentrosClienteB = [CentroDeB];
        var cut = Renderizar();
        await PulsarNuevoProyectoAsync(cut);
        cut.FindAll(".aviso-requisito").Should().BeEmpty();
        await SelectDelAlta(cut, "Cliente").ChangeAsync(new ChangeEventArgs { Value = ClienteId.ToString() });
        RequisitosDeAltaTests.Comprobar(cut, "/centros?accion=crear", "Crear proyecto");
        await SelectDelAlta(cut, "Cliente").ChangeAsync(new ChangeEventArgs { Value = ClienteBId.ToString() });
        RequisitosDeAltaTests.Comprobar(cut, null, "Crear proyecto");
    }

    [Fact]
    public async Task Mientras_carga_y_si_falla_el_selector_de_Centros_no_se_invita_a_crear()
    {
        var cut = Renderizar();
        await PulsarNuevoProyectoAsync(cut);
        var espera = _mediator.Retener(q => q is ObtenerCentrosParaSelectorQuery);
        var cambio = SelectDelAlta(cut, "Cliente").ChangeAsync(new ChangeEventArgs { Value = ClienteId.ToString() });
        cut.WaitForAssertion(() => BotonConTexto(cut, ".drawer-panel button", "Crear proyecto").HasAttribute("disabled").Should().BeTrue());
        cut.FindAll(".aviso-requisito").Should().BeEmpty();
        await cut.InvokeAsync(() => espera.SetException(new InvalidOperationException("Centros no disponibles")));
        await cambio;
        cut.Find(".drawer-panel").TextContent.Should().Contain("No pudimos cargar los centros");
        cut.FindAll(".aviso-requisito").Should().BeEmpty();
    }
}
