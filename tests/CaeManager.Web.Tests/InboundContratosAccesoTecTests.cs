using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using System.Security.Claims;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Contratos de acceso» de la Empresa contratista (maqueta «Acceso a Centros · confirmar, asignar y emitir», tableros 1.3 a
/// 1.5): la lista por Cliente, confirmar al Cliente, aceptar un contrato suelto y sus estados. Sin «Rechazar» ni «Declinar»
/// en ningún sitio (decisión de Chris, 2026-12-05).
/// </summary>
public sealed class InboundContratosAccesoTecTests : BunitContext
{
    private static readonly Guid ConservasId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid DeltaId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid QuimicaId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid VigoId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid AlcalaId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private readonly ToastService _toasts = new();

    public InboundContratosAccesoTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton(_toasts);
        Services.AddScoped<AvisoAutorizacionUnica>();
        Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
    }

    private static ContratoAccesoTec Contrato(Guid id, string centro, EstadoContratoTec estado) =>
        new(id, centro, estado, new DateOnly(2026, 12, 14), new DateOnly(2027, 12, 14));

    private static IReadOnlyList<ClienteContratosTec> Datos() =>
    [
        new(ConservasId, "Conservas Rías Altas S.A.", ConfirmacionClienteTec.SinConfirmar,
            [Contrato(VigoId, "Fábrica Vigo Bouzas", EstadoContratoTec.PendienteDeAceptar), Contrato(Guid.NewGuid(), "Almacén Marín", EstadoContratoTec.PendienteDeAceptar)]),
        new(DeltaId, "Logística Delta Sur S.A.", ConfirmacionClienteTec.Confirmado,
            [Contrato(Guid.NewGuid(), "Plataforma Zaragoza Norte", EstadoContratoTec.Activo), Contrato(AlcalaId, "Centro Logístico Alcalá", EstadoContratoTec.PendienteDeAceptar),
             Contrato(Guid.NewGuid(), "Nave Cabanillas", EstadoContratoTec.Finalizado)]),
        new(QuimicaId, "Química Levante Norte S.L.", ConfirmacionClienteTec.Declinado,
            [Contrato(Guid.NewGuid(), "Planta Sagunto", EstadoContratoTec.PendienteDeAceptar), Contrato(Guid.NewGuid(), "Planta Tarragona Sur", EstadoContratoTec.Rechazado)]),
    ];

    private sealed class ContratosDoble(IReadOnlyList<ClienteContratosTec>? datos) : IContratosAccesoTenantTec
    {
        public int VecesObtenido { get; private set; }
        public bool FallaAlCargar { get; set; }
        public Guid? Confirmado { get; private set; }
        public Guid? Aceptado { get; private set; }
        public RespuestaDecisionTec Respuesta { get; set; } = new(ResultadoAccionTec.Hecho, ContratosAceptados: 2);
        public int VecesConfirmado { get; private set; }

        /// <summary>Si se da, la carga no termina hasta que se complete: deja la página en el estado de carga.</summary>
        public Task<PanoramaContratosTec?>? CargaRetenida { get; set; }

        /// <summary>Si se da, confirmar no responde hasta que se complete: la decisión queda en vuelo.</summary>
        public Task<RespuestaDecisionTec>? ConfirmacionRetenida { get; set; }

        public bool FallaAlConfirmar { get; set; }
        public bool AceptacionIncierta { get; set; }
        public bool ConfirmacionIncierta { get; set; }

        public Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default)
        {
            VecesObtenido++;
            if (CargaRetenida is { } retenida)
                return retenida;
            return FallaAlCargar ? throw new InvalidOperationException("caída")
                : Task.FromResult<PanoramaContratosTec?>(datos is null ? null : new PanoramaContratosTec(datos, TieneCuentaPropiaAdministradora: true));
        }

        public Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default)
        {
            Confirmado = tenantTceId;
            VecesConfirmado++;
            if (FallaAlConfirmar)
                throw new InvalidOperationException("caída al confirmar");
            if (ConfirmacionIncierta)
                throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
            return ConfirmacionRetenida ?? Task.FromResult(Respuesta);
        }

        public Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default)
        {
            Aceptado = contratoAccesoId;
            if (AceptacionIncierta)
                throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
            return Task.FromResult(Respuesta);
        }
    }

    private IRenderedComponent<MisContratosAcceso> Pintar(ContratosDoble doble)
    {
        Services.AddScoped<IContratosAccesoTenantTec>(_ => doble);
        return Render<MisContratosAcceso>();
    }

    private static IElement Grupo(IRenderedComponent<MisContratosAcceso> cut, Guid clienteId) =>
        cut.Find($"tr[data-cliente='{clienteId}']");

    private static IElement Fila(IRenderedComponent<MisContratosAcceso> cut, string centro) =>
        cut.FindAll("tbody tr[data-contrato]").Single(f => f.TextContent.Contains(centro));

    private static IReadOnlyList<string> Botones(IElement elemento) =>
        elemento.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public void Las_cifras_de_la_franja_cuentan_lo_que_dejan_la_busqueda_y_el_Cliente()
    {
        var cut = Pintar(new ContratosDoble(Datos()));
        var franja = cut.FindComponent<FranjaEstado>();
        var antes = franja.Instance.Recuentos!.Values.Sum();
        var pastilla = cut.FindComponent<PastillaFiltro>().Instance;

        cut.InvokeAsync(() => pastilla.ValorChanged.InvokeAsync(pastilla.Opciones.First().Valor));

        var porEstado = cut.FindAll("tbody tr[data-contrato]").GroupBy(f => f.GetAttribute("data-estado")!)
            .ToDictionary(g => g.Key, g => g.Count());
        franja.Instance.Recuentos.Should().BeEquivalentTo(porEstado);
        franja.Instance.Recuentos!.Values.Sum().Should().BeLessThan(antes);

        cut.Find("input[type=search]").Input("nadie");
        cut.WaitForAssertion(() => franja.Instance.Recuentos.Should().BeEmpty(), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task El_filtro_de_Centro_recalcula_la_franja_y_se_quita_con_el_chip()
    {
        var cut = Pintar(new ContratosDoble(Datos()));
        var todos = cut.FindAll("tr[data-contrato]").Count;
        var filtro = cut.FindComponents<PastillaFiltro>().Single(p => p.Instance.Etiqueta == "Centro").Instance;
        var centro = filtro.Opciones.First().Texto;
        await cut.InvokeAsync(() => filtro.ValorChanged.InvokeAsync(centro));
        var filas = cut.FindAll("tr[data-contrato]");
        filas.Should().NotBeEmpty().And.HaveCountLessThan(todos);
        filas.Select(f => f.QuerySelector("[data-enlace-contrato]")!.TextContent).Should().OnlyContain(nombre => nombre == centro);
        cut.FindComponent<FranjaEstado>().Instance.Recuentos!.Values.Sum().Should().Be(filas.Count);
        cut.Find(".chip-filtro").TextContent.Trim().Should().Be($"Centro: {centro}");
        cut.Find(".chip-filtro-quitar").Click();
        cut.FindAll("tr[data-contrato]").Should().HaveCount(todos);
    }

    [Fact]
    public void El_filtro_de_Cliente_sale_como_chip_y_Limpiar_todo_devuelve_la_lista()
    {
        var cut = Pintar(new ContratosDoble(Datos()));
        var todos = cut.FindAll("tbody tr[data-contrato]").Count;
        var pastilla = cut.FindComponent<PastillaFiltro>().Instance;
        var cliente = pastilla.Opciones.First();

        cut.InvokeAsync(() => pastilla.ValorChanged.InvokeAsync(cliente.Valor));

        cut.FindAll("tbody tr[data-cliente]").Should().ContainSingle();
        cut.Find(".chip-filtro").TextContent.Trim().Should().Be($"Cliente: {cliente.Texto}");

        cut.Find(".limpiar-filtros-barra").Click();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(todos);
            cut.FindAll(".chip-filtro").Should().BeEmpty();
        }, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Lista_agrupa_por_Cliente_con_su_confirmacion_y_todos_los_estados_en_tono_neutro()
    {
        var cut = Pintar(new ContratosDoble(Datos()));

        Grupo(cut, ConservasId).TextContent.Should().Contain("Cliente nuevo: sin confirmar").And.Contain("2 contratos");
        Grupo(cut, DeltaId).TextContent.Should().Contain("Confirmado").And.Contain("3 contratos");
        Grupo(cut, QuimicaId).TextContent.Should().Contain("Declinado").And.Contain("puedes cambiar la decisión");
        Fila(cut, "Fábrica Vigo Bouzas").TextContent.Should().Contain("Pendiente de aceptar").And.Contain("14/12/2026 – 14/12/2027");
        Fila(cut, "Plataforma Zaragoza Norte").TextContent.Should().Contain("Activo");
        Fila(cut, "Nave Cabanillas").TextContent.Should().Contain("Finalizado");
        Fila(cut, "Planta Tarragona Sur").TextContent.Should().Contain("Contrato rechazado");
        // n.º 14: el ciclo de vida va en neutro; el semáforo se reserva a vigencia y cumplimiento.
        cut.FindAll("table .badge").Should().OnlyContain(b => b.ClassList.Contains("badge-neutro"));
        cut.Find("h1").TextContent.Should().Contain("Mis contratos de acceso");
        cut.Markup.Should().Contain("7 contratos de acceso");
    }

    [Fact]
    public void Ni_Rechazar_ni_Declinar_se_ofrecen_en_ningun_sitio()
    {
        var cut = Pintar(new ContratosDoble(Datos()));

        Botones(cut.Find("table")).Should().NotContain(t => t.Contains("Rechazar") || t.Contains("Declinar"));
        Botones(Grupo(cut, ConservasId)).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
        Botones(Grupo(cut, QuimicaId)).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
        Botones(Grupo(cut, DeltaId)).Should().BeEmpty("un Cliente ya confirmado no tiene nada que confirmar");
    }

    [Fact]
    public void Aceptar_solo_sale_en_los_pendientes_y_con_el_Cliente_declinado_esta_deshabilitado_con_su_motivo()
    {
        var cut = Pintar(new ContratosDoble(Datos()));

        Botones(Fila(cut, "Fábrica Vigo Bouzas")).Should().Equal("Aceptar contrato", "Vista rápida");
        Botones(Fila(cut, "Plataforma Zaragoza Norte")).Should().Equal("Vista rápida");
        Botones(Fila(cut, "Planta Tarragona Sur")).Should().Equal(["Vista rápida"], "un contrato rechazado no se reabre");
        var sagunto = Fila(cut, "Planta Sagunto");
        sagunto.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        sagunto.TextContent.Should().Contain("Confirma antes al Cliente");
        Fila(cut, "Fábrica Vigo Bouzas").QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "Confirmar al Cliente y aceptar sus contratos pendientes", "Aceptar contrato", "Vista rápida")]
    [InlineData("ca-ES", "Confirmar el Client i acceptar els seus contractes pendents", "Acceptar el contracte", "Vista ràpida")]
    public void Confirmar_al_Cliente_dice_que_acepta_los_pendientes_sin_prometer_cuantos_y_el_filtro_no_lo_cambia(
        string cultura, string confirmar, string aceptar, string vista)
    {
        using var _ = new CulturaTemporal(cultura);
        var cut = Pintar(new ContratosDoble(Datos()));
        Botones(Grupo(cut, QuimicaId)).Should().Equal(confirmar);

        cut.Find("input[type=search]").Input("Vigo");

        cut.WaitForAssertion(() => cut.FindAll("tbody tr[data-contrato]").Should().ContainSingle(), TimeSpan.FromSeconds(3));
        Botones(Grupo(cut, ConservasId)).Should().Equal(confirmar);
        Botones(Fila(cut, "Fábrica Vigo Bouzas")).Should().Equal(aceptar, vista);
    }

    [Theory]
    [InlineData("es-ES", "documentos generales", "Trabajadores", "contratos de acceso pendientes")]
    [InlineData("ca-ES", "documents generals", "Treballadors", "contractes d’accés pendents")]
    public void Antes_de_confirmar_se_nombra_la_razon_social_y_la_lectura_y_cancelar_no_decide(
        string cultura, string generales, string trabajadores, string pendientes)
    {
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(cultura);
        var doble = new ContratosDoble(Datos());
        var cut = Pintar(doble);
        Grupo(cut, ConservasId).QuerySelector("button")!.Click();

        var dialogo = cut.Find("[role=dialog], [role=alertdialog]");
        dialogo.TextContent.Should().Contain("Conservas Rías Altas S.A.")
            .And.Contain(generales).And.Contain(trabajadores).And.Contain(pendientes);
        doble.VecesConfirmado.Should().Be(0);
        dialogo.QuerySelector("[data-foco-inicial]")!.Click();
        cut.FindAll("[role=dialog], [role=alertdialog]").Should().BeEmpty();
        doble.VecesConfirmado.Should().Be(0);
    }

    [Fact]
    public void La_confirmacion_abierta_se_retira_al_cambiar_de_cuenta_sin_navegar()
    {
        static Task<AuthenticationState> Cuenta() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "cookie"))));
        var doble = new ContratosDoble(Datos());
        Services.AddScoped<IContratosAccesoTenantTec>(_ => doble);
        var marco = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, Cuenta()).AddChildContent<MisContratosAcceso>(_ => { }));
        var lista = marco.FindComponent<MisContratosAcceso>();
        Grupo(lista, ConservasId).QuerySelector("button")!.Click();
        lista.Find("[data-confirma]");

        doble.CargaRetenida = Task.FromResult<PanoramaContratosTec?>(null);
        marco.Render(p => p.Add(c => c.Value, Cuenta()).AddChildContent<MisContratosAcceso>(_ => { }));

        doble.VecesObtenido.Should().Be(2);
        marco.FindAll("[data-confirma], tr[data-cliente]").Should().BeEmpty();
        doble.VecesConfirmado.Should().Be(0);
    }

    [Fact]
    public void Confirmar_al_Cliente_lo_envia_avisa_de_los_contratos_aceptados_y_recarga()
    {
        var doble = new ContratosDoble(Datos());
        var cut = Pintar(doble);
        var cargas = doble.VecesObtenido;

        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();

        doble.Confirmado.Should().Be(ConservasId);
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito
            && m.Mensaje == "Has confirmado a Conservas Rías Altas S.A. y has aceptado sus 2 contratos de acceso.");
        doble.VecesObtenido.Should().Be(cargas + 1);
    }

    [Fact]
    public void Aceptar_un_contrato_pide_confirmacion_con_sus_datos_y_al_confirmar_lo_acepta()
    {
        var doble = new ContratosDoble(Datos()) { Respuesta = new RespuestaDecisionTec(ResultadoAccionTec.Hecho) };
        var cut = Pintar(doble);

        Fila(cut, "Centro Logístico Alcalá").QuerySelector("button")!.Click();

        var dialogo = cut.Find("[role=dialog], [role=alertdialog]");
        dialogo.TextContent.Should().Contain("¿Aceptar el contrato de acceso de Centro Logístico Alcalá?")
            .And.Contain("Logística Delta Sur S.A.").And.Contain("El contrato pasa a Activo");
        doble.Aceptado.Should().BeNull("hasta confirmar en el diálogo no se envía nada");

        dialogo.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Aceptar contrato").Click();

        doble.Aceptado.Should().Be(AlcalaId);
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito
            && m.Mensaje == "Has aceptado el contrato de Centro Logístico Alcalá.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Si_la_aceptacion_es_incierta_solo_recarga_los_contratos(bool fallaLaRecarga)
    {
        var doble = new ContratosDoble(Datos()) { AceptacionIncierta = true };
        var cut = Pintar(doble);
        doble.FallaAlCargar = fallaLaRecarga;
        Fila(cut, "Centro Logístico Alcalá").QuerySelector("button")!.Click();
        cut.Find("[role=dialog], [role=alertdialog]").QuerySelectorAll("button")
            .Single(b => b.TextContent.Trim() == "Aceptar contrato").Click();

        doble.Aceptado.Should().Be(AlcalaId);
        doble.VecesObtenido.Should().Be(2);
        cut.FindAll("[role=dialog], [role=alertdialog]").Should().BeEmpty();
        _toasts.Mensajes.Should().BeEmpty();
        if (fallaLaRecarga)
        {
            cut.Find("[role=alert]").TextContent.Should().Contain("No se han podido cargar los contratos de acceso")
                .And.NotContain("Vuelve a intentarlo");
            doble.FallaAlCargar = false;
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();
            doble.VecesObtenido.Should().Be(3);
        }

        var fila = Fila(cut, "Centro Logístico Alcalá");
        fila.GetAttribute("data-contrato").Should().Be(AlcalaId.ToString());
        fila.GetAttribute("data-estado").Should().Be(nameof(EstadoContratoTec.PendienteDeAceptar));
        fila.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        fila.QuerySelector("[role=status]")!.TextContent.Should().Be("No sabemos si se ha aceptado. Vuelve a cargar la página para comprobarlo.");
        Fila(cut, "Fábrica Vigo Bouzas").QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "No sabemos si la confirmación se ha guardado. Vuelve a cargar la página para comprobarlo.")]
    [InlineData("ca-ES", "No sabem si la confirmació s'ha desat. Torna a carregar la pàgina per comprovar-ho.")]
    public void Si_la_confirmacion_del_cliente_es_incierta_se_dice_y_no_se_puede_repetir(string cultura, string aviso)
    {
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(cultura);
        var doble = new ContratosDoble(Datos()) { ConfirmacionIncierta = true };
        var cut = Pintar(doble);
        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();

        doble.VecesConfirmado.Should().Be(1);
        doble.VecesObtenido.Should().Be(2);
        var grupo = Grupo(cut, ConservasId);
        grupo.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        grupo.QuerySelector("[role=status]")!.TextContent.Should().Be(aviso);
    }

    [Fact]
    public void Una_segunda_aceptacion_incierta_conserva_la_primera_y_bloquea_la_confirmacion_conjunta_que_la_repetiria()
    {
        var cut = Pintar(new ContratosDoble(Datos()) { AceptacionIncierta = true });
        foreach (var centro in new[] { "Centro Logístico Alcalá", "Fábrica Vigo Bouzas" })
        {
            Fila(cut, centro).QuerySelector("button")!.Click();
            cut.Find("[role=dialog], [role=alertdialog]").QuerySelectorAll("button")
                .Single(b => b.TextContent.Trim() == "Aceptar contrato").Click();
        }

        Fila(cut, "Centro Logístico Alcalá").QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        Fila(cut, "Fábrica Vigo Bouzas").QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        Grupo(cut, ConservasId).QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        Fila(cut, "Almacén Marín").QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Si_quien_mira_no_puede_decidir_pasa_a_solo_lectura_con_el_aviso_y_sin_botones()
    {
        var doble = new ContratosDoble(Datos())
        {
            Respuesta = new RespuestaDecisionTec(ResultadoAccionTec.Error, "Solo un Administrador con cuenta…", SinPermisoParaDecidir: true),
        };
        var cut = Pintar(doble);

        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();

        cut.Find("[data-sin-permiso]").TextContent.Should().Contain("Solo un Administrador con cuenta en esta Empresa contratista");
        cut.Find("table").QuerySelectorAll("button").Should().OnlyContain(b => b.TextContent.Trim() == "Vista rápida",
            "consultar no es decidir");
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error);
    }

    [Fact]
    public void Un_fallo_de_negocio_muestra_su_motivo_y_sigue_pudiendo_decidir()
    {
        var doble = new ContratosDoble(Datos())
        {
            Respuesta = new RespuestaDecisionTec(ResultadoAccionTec.Error, "Este contrato de acceso ya no espera tu respuesta."),
        };
        var cut = Pintar(doble);

        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();

        _toasts.Mensajes.Should().ContainSingle(m => m.Mensaje == "Este contrato de acceso ya no espera tu respuesta.");
        cut.FindAll("[data-sin-permiso]").Should().BeEmpty();
        Botones(Grupo(cut, ConservasId)).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
    }

    [Fact]
    public void La_franja_y_el_buscador_filtran_por_estado_y_por_Cliente_o_Centro()
    {
        var cut = Pintar(new ContratosDoble(Datos()));

        cut.Find("button.franja-estado-boton[data-estado='Rechazado']").Click();
        cut.FindAll("tbody tr[data-contrato]").Should().ContainSingle().Which.TextContent.Should().Contain("Planta Tarragona Sur");
        cut.FindAll("tbody tr[data-cliente]").Should().ContainSingle("solo queda el Cliente con algún contrato que pasa el filtro");

        cut.FindAll("button.franja-estado-boton").First().Click();
        cut.Find("input[type=search]").Input("Alcalá");
        cut.WaitForAssertion(() => cut.FindAll("tbody tr[data-contrato]").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Centro Logístico Alcalá"), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Sin_permiso_para_verlos_lo_dice_y_no_enseña_ninguna_lista()
    {
        var cut = Pintar(new ContratosDoble(null));

        cut.Markup.Should().Contain("No tienes permiso para ver los contratos de acceso");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Sin_contratos_enseña_el_estado_vacio()
    {
        var cut = Pintar(new ContratosDoble([]));

        cut.Markup.Should().Contain("No hay contratos de acceso visibles")
            .And.Contain("participará más adelante");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Si_no_carga_lo_dice_y_volver_a_cargar_lo_reintenta()
    {
        var doble = new ContratosDoble(Datos()) { FallaAlCargar = true };
        var cut = Pintar(doble);

        cut.Find("[role=alert]").TextContent.Should().Contain("No se han podido cargar los contratos de acceso");
        doble.FallaAlCargar = false;
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(7);
    }

    [Fact]
    public void Quien_lee_enlaza_con_contratos_de_acceso()
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeFijo());

        var cut = Render<QuienLeeMisDocumentos>();

        cut.Find("a[data-enlace-contratos]").GetAttribute("href").Should().Be("/inbound/mis-contratos-acceso");
    }

    [Fact]
    public void En_ejecucion_la_pantalla_usa_el_adaptador_con_backend()
    {
        var servicios = new ServiceCollection();
        servicios.AddInboundTenantTec();

        servicios.Should().ContainSingle(d => d.ServiceType == typeof(IContratosAccesoTenantTec))
            .Which.ImplementationType.Should().Be(typeof(ContratosAccesoTenantTecConBackend));
    }

    [Fact]
    public void Mientras_carga_enseña_el_esqueleto_y_ninguna_lista()
    {
        var carga = new TaskCompletionSource<PanoramaContratosTec?>();
        var cut = Pintar(new ContratosDoble(Datos()) { CargaRetenida = carga.Task });

        cut.Find("[aria-busy=true]").Should().NotBeNull();
        cut.FindAll("table").Should().BeEmpty();

        carga.SetResult(new PanoramaContratosTec(Datos(), TieneCuentaPropiaAdministradora: true));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(7));
    }

    [Theory]
    [InlineData(EstadoContratoTec.Suspendido, "Suspendido")]
    [InlineData(EstadoContratoTec.Cancelado, "Cancelado")]
    public void Suspendido_y_Cancelado_tienen_su_rotulo_neutro_y_ninguna_accion(EstadoContratoTec estado, string rotulo)
    {
        var cut = Pintar(new ContratosDoble(
            [new(DeltaId, "Logística Delta Sur S.A.", ConfirmacionClienteTec.Confirmado, [Contrato(AlcalaId, "Centro Logístico Alcalá", estado)])]));

        var fila = Fila(cut, "Centro Logístico Alcalá");
        fila.QuerySelector(".badge")!.TextContent.Trim().Should().Be(rotulo);
        fila.QuerySelector(".badge")!.ClassList.Should().Contain("badge-neutro");
        Botones(fila).Should().Equal(["Vista rápida"], "consultar es lo único que se ofrece");
    }

    [Fact]
    public void Si_la_decision_lanza_conserva_la_lista_y_avisa_con_el_error_generico()
    {
        var doble = new ContratosDoble(Datos()) { FallaAlConfirmar = true };
        var cut = Pintar(doble);

        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();

        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error && m.Mensaje == "No se ha podido confirmar al Cliente. Inténtalo de nuevo.");
        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(7);
        Botones(Grupo(cut, ConservasId)).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
    }

    [Fact]
    public void Con_una_decision_en_vuelo_no_sale_una_segunda()
    {
        var respuesta = new TaskCompletionSource<RespuestaDecisionTec>();
        var doble = new ContratosDoble(Datos()) { ConfirmacionRetenida = respuesta.Task };
        var cut = Pintar(doble);

        Grupo(cut, ConservasId).QuerySelector("button")!.Click();
        doble.VecesConfirmado.Should().Be(0);
        cut.Find("[data-confirma]").Click();
        var otro = Grupo(cut, QuimicaId).QuerySelector("button")!;
        otro.HasAttribute("disabled").Should().BeTrue();
        try
        {
            otro.Click();
        }
        catch (Exception excepcion) when (excepcion is not Xunit.Sdk.XunitException)
        {
            // bUnit puede negarse a pulsar un botón deshabilitado; lo que importa es que no sale una segunda decisión.
        }

        doble.VecesConfirmado.Should().Be(1);
        respuesta.SetResult(new RespuestaDecisionTec(ResultadoAccionTec.Hecho));
        cut.WaitForAssertion(() => Grupo(cut, QuimicaId).QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse());
    }
    // ---- Adaptador con backend -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(EstadoContratoAcceso.PendienteDeConfirmar), EstadoContratoTec.PendienteDeAceptar)]
    [InlineData(nameof(EstadoContratoAcceso.Activo), EstadoContratoTec.Activo)]
    [InlineData(nameof(EstadoContratoAcceso.Suspendido), EstadoContratoTec.Suspendido)]
    [InlineData(nameof(EstadoContratoAcceso.Finalizado), EstadoContratoTec.Finalizado)]
    [InlineData(nameof(EstadoContratoAcceso.Cancelado), EstadoContratoTec.Cancelado)]
    [InlineData(nameof(EstadoContratoAcceso.Rechazado), EstadoContratoTec.Rechazado)]
    public void El_adaptador_traduce_cada_estado_que_guarda_la_base(string crudo, EstadoContratoTec esperado) =>
        ContratosAccesoTenantTecConBackend.Traducir(crudo).Should().Be(esperado);

    [Fact]
    public void El_adaptador_falla_ante_un_estado_desconocido_en_vez_de_enseñarlo_en_crudo()
    {
        var traducir = () => ContratosAccesoTenantTecConBackend.Traducir("Inventado");
        traducir.Should().Throw<ArgumentOutOfRangeException>();
        Enum.GetValues<EstadoContratoAcceso>().Select(e => ContratosAccesoTenantTecConBackend.Traducir(e.ToString()))
            .Should().OnlyHaveUniqueItems("cada estado de la base tiene su rótulo");
    }

    [Theory]
    [MemberData(nameof(ErroresSinPermiso))]
    public async Task El_adaptador_marca_sin_permiso_a_la_cuenta_que_no_puede_decidir_con_un_texto_breve_propio(string codigo)
    {
        var error = new[] { AutorizacionLecturaAutoridad.SoloAdministrador, DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia }
            .Single(e => e.Codigo == codigo);
        var adaptador = Adaptador(new MediadorFijo(Result.Fallo<DecisionTenantTceDto>(error), Result.Fallo<ResultadoDecisionContratoTec>(error)));

        var confirmar = await adaptador.ConfirmarClienteAsync(ConservasId);
        confirmar.SinPermisoParaDecidir.Should().BeTrue();
        confirmar.Mensaje.Should().Be("No puedes decidir sobre estos contratos de acceso.", "el toast no repite el aviso de solo lectura");
        (await adaptador.AceptarContratoAsync(VigoId)).SinPermisoParaDecidir.Should().BeTrue();
    }

    public static TheoryData<string> ErroresSinPermiso() => new()
    {
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
    };

    [Fact]
    public async Task El_adaptador_dice_que_no_se_decide_en_nombre_de_otro_sin_hablar_de_otra_organizacion_ni_dejar_la_lista_en_solo_lectura()
    {
        var error = DecisionesTenantTecErrores.SinActuarEnNombreDeOtro;
        var adaptador = Adaptador(new MediadorFijo(Result.Fallo<DecisionTenantTceDto>(error), Result.Fallo<ResultadoDecisionContratoTec>(error)));

        var respuesta = await adaptador.AceptarContratoAsync(VigoId);

        respuesta.SinPermisoParaDecidir.Should().BeFalse();
        respuesta.Mensaje.Should().Be("Esta decisión solo se toma con tu propia cuenta, no en nombre de otra persona ni desde un acceso de soporte.");
        respuesta.Mensaje.Should().NotContain("organización");
    }

    [Fact]
    public async Task El_adaptador_dice_que_el_Cliente_ya_no_tiene_contratos_cuando_confirmar_no_encuentra_ninguno()
    {
        var adaptador = Adaptador(new MediadorFijo(
            Result.Fallo<DecisionTenantTceDto>(ConsentimientoLecturaErrores.SinContratoVinculado),
            Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.ContratoNoEncontrado)));

        (await adaptador.ConfirmarClienteAsync(ConservasId)).Mensaje
            .Should().Be("Este Cliente ya no tiene contratos de acceso contigo. Vuelve a cargar la página.");
    }

    [Fact]
    public async Task El_adaptador_confirma_con_Confirmar_true_y_acepta_con_la_decision_Aceptar()
    {
        var mediador = new MediadorFijo(
            Result.Exito(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 3)), Result.Exito(ResultadoDecisionContratoTec.Aceptado));
        var adaptador = Adaptador(mediador);

        var confirmado = await adaptador.ConfirmarClienteAsync(ConservasId);
        confirmado.Should().Be(new RespuestaDecisionTec(ResultadoAccionTec.Hecho, ContratosAceptados: 3));
        mediador.Recibidos.OfType<DecidirTenantTceCommand>().Should().ContainSingle().Which.Should().Be(new DecidirTenantTceCommand(ConservasId, true));

        (await adaptador.AceptarContratoAsync(VigoId)).Resultado.Should().Be(ResultadoAccionTec.Hecho);
        mediador.Recibidos.OfType<DecidirContratoAccesoTecCommand>().Should().ContainSingle()
            .Which.Should().Be(new DecidirContratoAccesoTecCommand(VigoId, DecisionContratoTec.Aceptar));
    }

    [Fact]
    public async Task El_aviso_de_propia_actividad_no_se_confunde_con_perdida_de_permiso()
    {
        var adaptador = Adaptador(new MediadorFijo(
            Result.Fallo<DecisionTenantTceDto>(DecisionesTenantTecErrores.YaDecidido),
            Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.PropiaActividadPendiente)));
        var respuesta = await adaptador.AceptarContratoAsync(VigoId);
        respuesta.Should().Be(new RespuestaDecisionTec(ResultadoAccionTec.Error,
            "El Cliente debe aclarar la propia actividad antes de que puedas aceptar el contrato."));
    }

    [Fact]
    public async Task El_adaptador_traduce_un_contrato_que_ya_no_espera_sin_pasar_a_solo_lectura()
    {
        var adaptador = Adaptador(new MediadorFijo(
            Result.Fallo<DecisionTenantTceDto>(DecisionesTenantTecErrores.YaDecidido),
            Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.ContratoNoPendiente)));

        var respuesta = await adaptador.AceptarContratoAsync(VigoId);

        respuesta.Should().Be(new RespuestaDecisionTec(ResultadoAccionTec.Error, "Este contrato de acceso ya no espera tu respuesta."));
        (await adaptador.ConfirmarClienteAsync(ConservasId)).Mensaje.Should().Be("Ya habías confirmado a este Cliente.");
    }

    /// <summary>Regla n.º 2 (R1-05): el par se rechazó con la vista abierta; el toast dice lo mismo que la fila declinada.</summary>
    [Fact]
    public async Task El_adaptador_traduce_el_par_rechazado_al_texto_de_confirmar_antes_al_Cliente()
    {
        var adaptador = Adaptador(new MediadorFijo(
            Result.Fallo<DecisionTenantTceDto>(DecisionesTenantTecErrores.YaDecidido),
            Result.Fallo<ResultadoDecisionContratoTec>(DecisionesTenantTecErrores.ConfirmaAntesAlCliente)));

        (await adaptador.AceptarContratoAsync(VigoId))
            .Should().Be(new RespuestaDecisionTec(ResultadoAccionTec.Error, "Confirma antes al Cliente"));
    }

    private static TenantTceQuienLeeDto Par(Guid id, string? nombre, EstadoConfirmacionPar confirmacion, params ContratoQuienLeeDto[] contratos) =>
        new(id, nombre, null, confirmacion, 0, null, contratos, EstadoLecturaTenantTce.SinConfirmar);

    private static ContratoQuienLeeDto ContratoLeido(Guid id, string? centro, string estado) =>
        new(id, Guid.NewGuid(), centro, estado, new DateOnly(2026, 12, 1), new DateOnly(2027, 11, 30), false);

    /// <summary>El panorama de «Quién lee» con un par rechazado sin nombre, uno sin contratos (solo revocación) y uno confirmado.</summary>
    private static QuienLeeDto Panorama() => new(null,
    [
        Par(QuimicaId, null, EstadoConfirmacionPar.Rechazado, ContratoLeido(VigoId, null, nameof(EstadoContratoAcceso.PendienteDeConfirmar))),
        Par(Guid.NewGuid(), "Sin contratos S.L.", EstadoConfirmacionPar.Confirmado),
        Par(DeltaId, "Logística Delta Sur S.A.", EstadoConfirmacionPar.Confirmado,
            ContratoLeido(AlcalaId, "Centro Logístico Alcalá", nameof(EstadoContratoAcceso.Activo))),
    ], TieneCuentaPropiaAdministradora: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Confirmar_y_aceptar_dependen_de_la_cuenta_propia_desde_la_primera_consulta(bool cuentaPropia)
    {
        var panorama = new QuienLeeDto(null,
            [Par(ConservasId, "Conservas Rías Altas S.A.", EstadoConfirmacionPar.SinDecidir,
                ContratoLeido(VigoId, "Fábrica Vigo Bouzas", nameof(EstadoContratoAcceso.PendienteDeConfirmar))),
             Par(DeltaId, "Logística Delta Sur S.A.", EstadoConfirmacionPar.SinDecidir,
                ContratoLeido(AlcalaId, "Centro Logístico Alcalá", nameof(EstadoContratoAcceso.Activo)))], cuentaPropia);
        var mediador = new MediadorFijo(panorama: panorama);
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<IContratosAccesoTenantTec, ContratosAccesoTenantTecConBackend>();

        var cut = Render<MisContratosAcceso>();

        var grupo = Grupo(cut, ConservasId);
        var fila = Fila(cut, "Fábrica Vigo Bouzas");
        if (cuentaPropia)
        {
            Botones(grupo).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
            Botones(Grupo(cut, DeltaId)).Should().Equal("Confirmar al Cliente y aceptar sus contratos pendientes");
            Botones(fila).Should().Equal("Aceptar contrato", "Vista rápida");
            cut.FindAll("tbody button[disabled]").Should().BeEmpty();
        }
        else
        {
            cut.FindAll("[data-sin-permiso]").Should().ContainSingle();
            Botones(grupo).Should().BeEmpty();
            Botones(Grupo(cut, DeltaId)).Should().BeEmpty();
            Botones(fila).Should().Equal("Vista rápida");
        }
        mediador.Recibidos.Should().ContainSingle().Which.Should().BeOfType<ObtenerQuienLeeQuery>();
    }

    [Fact]
    public async Task El_adaptador_lee_los_Clientes_con_contratos_traduce_el_rechazo_del_par_a_Declinado_y_pone_textos_de_respaldo()
    {
        var adaptador = Adaptador(new MediadorFijo(panorama: Panorama()));

        var clientes = (await adaptador.ObtenerAsync())!.Clientes;

        clientes.Should().HaveCount(2, "un Cliente sin contratos (solo con una revocación) no sale en la lista");
        var declinado = clientes.Single(c => c.TenantTceId == QuimicaId);
        declinado.Confirmacion.Should().Be(ConfirmacionClienteTec.Declinado);
        declinado.Cliente.Should().Be("Cliente sin nombre disponible");
        declinado.Contratos.Should().ContainSingle().Which.Should().Be(new ContratoAccesoTec(
            VigoId, "Centro sin nombre disponible", EstadoContratoTec.PendienteDeAceptar, new DateOnly(2026, 12, 1), new DateOnly(2027, 11, 30)));
        clientes.Single(c => c.TenantTceId == DeltaId).Confirmacion.Should().Be(ConfirmacionClienteTec.Confirmado);
    }

    [Fact]
    public async Task El_adaptador_devuelve_null_si_la_Query_no_deja_ver_nada()
    {
        (await Adaptador(new MediadorFijo(panorama: null)).ObtenerAsync()).Should().BeNull();
    }

    [Fact]
    public void Con_el_adaptador_real_el_Cliente_declinado_no_deja_aceptar()
    {
        Services.AddScoped<IMediator>(_ => new MediadorFijo(panorama: Panorama()));
        Services.AddScoped<IContratosAccesoTenantTec, ContratosAccesoTenantTecConBackend>();
        var cut = Render<MisContratosAcceso>();

        Grupo(cut, QuimicaId).TextContent.Should().Contain("Declinado");
        var fila = Fila(cut, "Centro sin nombre disponible");
        fila.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        fila.TextContent.Should().Contain("Confirma antes al Cliente");
    }

    [Fact]
    public void Con_el_adaptador_real_sin_panorama_sale_sin_permiso()
    {
        Services.AddScoped<IMediator>(_ => new MediadorFijo(panorama: null));
        Services.AddScoped<IContratosAccesoTenantTec, ContratosAccesoTenantTecConBackend>();
        var cut = Render<MisContratosAcceso>();

        cut.Markup.Should().Contain("No tienes permiso para ver los contratos de acceso");
        cut.FindAll("table").Should().BeEmpty();
    }
    private ContratosAccesoTenantTecConBackend Adaptador(IMediator mediador) =>
        new(mediador, Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    /// <summary>Responde a cada Command con lo que se le dio y guarda lo que recibió. Ninguna otra petición se espera.</summary>
    private sealed class MediadorFijo(
        Result<DecisionTenantTceDto>? alConfirmar = null, Result<ResultadoDecisionContratoTec>? alDecidir = null, QuienLeeDto? panorama = null) : IMediator
    {
        public List<object> Recibidos { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidos.Add(request);
            object? respuesta = request switch
            {
                DecidirTenantTceCommand => alConfirmar,
                DecidirContratoAccesoTecCommand => alDecidir,
                ObtenerQuienLeeQuery => panorama,
                _ => throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}"),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class QuienLeeFijo : IQuienLeeTenantTec
    {
        public bool Disponible => true;
        public bool RegistroDisponible => false;

        public Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default) =>
            Task.FromResult<PanoramaLecturaTec?>(new PanoramaLecturaTec(
                new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), null),
                [new LecturaClienteTec(ConservasId, "Conservas Rías Altas S.A.", 1, ["Fábrica Vigo Bouzas"], 0, 0, null, null, EstadoLecturaClienteTec.SinConfirmar)],
                TieneCuentaPropiaAdministradora: true));

        public Task<RegistroLecturaTec?> RegistroAsync(FiltroAperturas filtro, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RespuestaAccionTec> ConcederAutorizacionUnicaAsync(
            string versionMostrada, EmpresaAutorizanteTec autorizanteMostrada, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<RespuestaAccionTec> RevocarAutorizacionUnicaAsync(Guid consentimientoId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RespuestaAccionTec> AutorizarAsync(Guid clienteEmpresarialId, Guid revocacionId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<RespuestaAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
