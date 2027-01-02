using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaAgrupada;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Common;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratasParaSelector;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesSinRespuesta;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Bandeja.Components;
using CaeManager.Web.Features.Dashboard.Components;
using CaeManager.Web.Features.Dashboard.Pages;
using CaeManager.Web.Features.IncorporacionCartera.Components;
using CaeManager.Web.Services;
using CaeManager.Web.Services.Autorizacion;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using static CaeManager.Web.Tests.BandejaDatosDePrueba;
using DobleDeServicio = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Inicio (<c>/</c>) contra el mockup <c>Inicio TALVEG.dc.html</c>.
///
/// <para>
/// Lo que el mockup añade y estos casos observan: la fecha de hoy y el
/// indicador de sistema en la cabecera, el recuento de «Qué llegó sin ver», la
/// línea «N grupos · M bloquean acceso» de «Requiere atención», la tarjeta de
/// cierre con salida al Calendario y la salida a «Mi trabajo» / «Visitas»
/// siempre visible. Y lo que el mockup NO pinta pero el código hace y no se
/// puede perder: que «bloquea acceso» solo se afirme cuando hay un bloqueo real
/// (un requisito de ALTA NUEVA no bloquea nada), que el enlace del anillo y los
/// KPI sigan donde estaban, y que una carga superada no pise el dashboard ya
/// pintado ni deje consultas trabajando para nadie al retirarse la pantalla.
/// </para>
/// </summary>
public partial class InicioGen2Tests : BunitContext
{
    private static readonly Guid Refrielectric = Guid.NewGuid();
    private static readonly Guid MontajesEbro = Guid.NewGuid();
    private static readonly Guid CentroNorte = Guid.NewGuid();
    private static readonly Guid CentroSur = Guid.NewGuid();
    private static readonly Guid CervezasDuff = Guid.NewGuid();

    /// <summary>
    /// Módulo con el que Inicio quita la marca <c>?desde=login</c> (history.replaceState).
    /// Se declara explícito, y no solo Loose, para poder contar sus llamadas: en Loose
    /// una llamada sin configurar se registra y devuelve el valor por defecto.
    /// </summary>
    private readonly BunitJSModuleInterop _moduloMarca;

    public InicioGen2Tests()
    {
        // Sin ninguna ventana por delante, el aviso de contrato sale en cuanto llega su lectura.
        Services.AddScoped(_ => new CaeManager.Web.Features.Cumplimiento.VentanasObligatorias(null!));
        JSInterop.Mode = JSRuntimeMode.Loose;
        _moduloMarca = JSInterop.SetupModule("./js/marca-aterrizaje.js");
    }

    // ------------------------------------------------------------ contexto sin datos

    private static KpisDashboardDto KpisACero() => new(
        TrabajadoresActivos: 0, Centros: 0, DocumentosVencidos: 0, DocumentosUrgentes: 0,
        DocumentosProximos: 0, DocumentosVigentes: 0, VisitasProgramadas: 0, TasaCumplimientoDocumental: 0);

    [Fact]
    public void Sin_datos_el_Gestor_CAE_ve_los_tres_pasos_pero_no_puede_importar()
    {
        RequisitosDeAltaTests.Registrar(this);
        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() });

        cut.Find("#guia-titulo").TextContent.Should().Be("Pon en marcha tu organización");
        cut.FindAll(".guia-inicio li").Should().HaveCount(3);
        cut.Find(".guia-inicio a.boton-primario").GetAttribute("href").Should().Be("/empresas?accion=crear");
        cut.FindAll(".guia-inicio a").Should().ContainSingle();
        cut.Find(".guia-inicio .permiso").TextContent.Should().Contain("Coordinador CAE");
        cut.Find(".guia-inicio button[disabled]").TextContent.Trim().Should().Be("Nuevo trabajador");
        cut.FindAll(".guia-inicio .numero[aria-hidden=true]").Should().HaveCount(3);
        var ayuda = cut.Find(".guia-inicio button[disabled]").GetAttribute("aria-describedby");
        ayuda.Should().Be("guia-descripcion-1");
        cut.Find($"#{ayuda}").TextContent.Should().Contain("Sin ella no se pueden crear Trabajadores");
        cut.FindAll(".dashboard-resumen, .guia-inicio .hecho").Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.Administrador)]
    [InlineData(Roles.DireccionCae)]
    [InlineData(Roles.CoordinadorCae)]
    public void Con_Empresa_propia_se_puede_importar_o_ir_al_alta_manual(string rol)
    {
        RequisitosDeAltaTests.Registrar(this);
        var mediador = new MediadorDeInicio { Kpis = KpisACero(), Empresas = [new(Guid.NewGuid(), "Ebro")] };
        var cut = Renderizar(mediador, rol: rol);

        cut.Find(".guia-inicio .hecho").TextContent.Should().Contain("Da de alta tu Empresa");
        cut.FindAll(".guia-inicio a").Select(a => a.GetAttribute("href")).Should()
            .Equal("/importacion", "/trabajadores?accion=crear");
        mediador.ConsultasSubcontratas.Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Un_Administrador_sin_importacion_conserva_el_alta_manual(bool soloInbound, bool tecCerrado)
    {
        RequisitosDeAltaTests.Registrar(this);
        Services.AddSingleton(DobleDeServicio.De<ICriterioDeOutbound>(!soloInbound));
        Services.AddSingleton(DobleDeServicio.De<IOutboundCerradoTenantTec>(tecCerrado));
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero(),
            Empresas = [new(Guid.NewGuid(), "Ebro")]
        }, rol: Roles.Administrador);

        cut.FindAll(".guia-inicio a").Select(a => a.GetAttribute("href")).Should().Equal("/trabajadores?accion=crear");
        cut.Find(".guia-inicio .permiso").TextContent.Should().Contain("Coordinador CAE");
    }

    [Fact]
    public void Con_Centro_y_Subcontrata_pero_sin_Empresa_propia_solo_se_marca_el_segundo_paso()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { Centros = 1 },
            Subcontratas = [new(Guid.NewGuid(), "Ebro")]
        }, rol: Roles.Administrador);

        cut.Find(".guia-inicio .hecho").TextContent.Should().Contain("Importa tus Clientes");
        cut.FindAll(".guia-inicio a").Select(a => a.GetAttribute("href")).Should()
            .Equal("/empresas?accion=crear", "/trabajadores?accion=crear");
        cut.FindAll(".guia-inicio .hecho a, .guia-inicio .hecho button").Should().BeEmpty();
    }

    [Fact]
    public void Consulta_no_recibe_acciones_y_la_guia_se_traduce_al_catalan()
    {
        RequisitosDeAltaTests.Registrar(this);
        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() }, rol: Roles.Consulta, cultura: "ca-ES");

        cut.Find("#guia-titulo").TextContent.Should().Be("Posa en marxa la teva organització");
        cut.FindAll(".guia-inicio a, .guia-inicio button").Should().BeEmpty();
        cut.FindAll(".guia-inicio .permiso").Should().HaveCount(3);
    }

    [Fact]
    public void La_guia_marca_el_tercer_paso_sin_accion_si_recibe_el_Trabajador()
    {
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediadorDeInicio());
        this.ConRolDeEscritura();
        var guia = Render<PuestaEnMarcha>(p => p.Add(c => c.HayTrabajadores, true));
        guia.Find(".hecho").TextContent.Should().Contain("Revisa tu primer Trabajador");
        guia.FindAll(".hecho a, .hecho button").Should().BeEmpty();
    }

    [Fact]
    public void El_error_del_selector_no_se_interpreta_como_ausencia_de_Empresa_y_se_puede_reintentar()
    {
        var mediador = new MediadorDeInicio { Kpis = KpisACero(), FallarEmpresas = true };
        var cut = Renderizar(mediador);
        cut.FindAll(".guia-inicio").Should().BeEmpty();
        cut.Find("[role=alert] .estado-vacio").TextContent.Should().Contain("No pudimos cargar el panel");
        mediador.FallarEmpresas = false;
        cut.Find(".estado-vacio button").Click();
        cut.FindAll(".guia-inicio li").Should().HaveCount(3);
    }

    [Fact]
    public void El_aviso_del_contexto_sin_datos_se_muestra_en_catalan()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() }, cultura: "ca-ES");

        cut.Find("#guia-titulo").TextContent.Should().Be("Posa en marxa la teva organització");
        cut.Find(".guia-inicio > p").TextContent.Should().Contain("Tres passos. Quan estiguin fets, aquí veuràs el teu Inici de sempre.");
    }

    [Fact]
    public void Con_el_primer_Trabajador_se_recupera_el_panel()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } });

        cut.Markup.Should().NotContain("Pon en marcha tu organización");
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
    }

    // ------------------------------------------------ punto de extensión del Inicio (ADR-013, opción a)

    private sealed class SondaDeInicio : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder b)
        {
            b.OpenElement(0, "p");
            b.AddAttribute(1, "class", "sonda-de-inicio");
            b.AddContent(2, "sonda");
            b.CloseElement();
        }
    }

    private sealed class SondaQueLanza : ComponentBase
    {
        protected override void OnInitialized() => throw new InvalidOperationException("componente caído (simulado)");
    }

    private sealed class AvisosDePrueba(params AvisoContratoTec[] avisos) : IAvisoContratoTenantTec
    {
        public bool Disponible => true;
        public int Lecturas { get; private set; }

        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default)
        {
            Lecturas++;
            return Task.FromResult<IReadOnlyList<AvisoContratoTec>>(avisos);
        }

        public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default) =>
            Task.FromResult(ResultadoAccionTec.Hecho);
    }

    private static AvisoContratoTec AvisoPendiente() =>
        new(Guid.NewGuid(), "Logística Delta Sur S.A.", "LD", null, null, 2, null, "Desde el 01/12/2026", null, null, [], null, null, TienePendientes: true);

    private void RegistrarAviso(params AvisoContratoTec[] avisos)
    {
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisosDePrueba(avisos));
        Services.AddLogging();
        Services.AddSingleton(new ComponenteDeInicio(typeof(AvisoContratoNuevoAlInicio), 100));
    }

    private static IEnumerable<IElement> DialogosDelAviso(IRenderedComponent<Inicio> cut) =>
        cut.FindAll("[role=dialog]").Where(d => d.TextContent.Contains("Logística Delta Sur S.A."));

    [Fact]
    public void Con_un_aviso_pendiente_el_Inicio_pinta_el_aviso_de_contrato_nuevo_sobre_su_contenido()
    {
        RegistrarAviso(AvisoPendiente());

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } }, rol: Roles.Administrador);

        DialogosDelAviso(cut).Should().ContainSingle();
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("el aviso se suma al Inicio, no lo sustituye");
    }

    [Fact]
    public void Sin_avisos_el_Inicio_no_cambia_y_el_componente_si_se_monto()
    {
        var avisos = new AvisosDePrueba();
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        Services.AddLogging();
        Services.AddSingleton(new ComponenteDeInicio(typeof(AvisoContratoNuevoAlInicio), 100));

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } }, rol: Roles.GestorCae);

        avisos.Lecturas.Should().Be(1, "control positivo: ComponentesDeInicio montó el componente registrado");
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("el Inicio se pintó como siempre");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void El_aviso_sale_tambien_mientras_el_panel_carga()
    {
        RegistrarAviso(AvisoPendiente());
        var mediador = new MediadorDeInicio();
        mediador.Retenidas[1] = new TaskCompletionSource<BandejaAgrupadaDto>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        cut.FindAll(".esqueleto").Should().NotBeEmpty("control positivo: el panel sigue cargando");
        DialogosDelAviso(cut).Should().ContainSingle();
    }

    [Theory]
    [InlineData(typeof(SondaQueLanza))]
    [InlineData(typeof(SondaQueLanzaTrasUnAwait))]
    public void Un_componente_registrado_que_lanza_deja_el_resto_del_Inicio_y_a_los_demas_componentes_pintados(Type queLanza)
    {
        Services.AddSingleton(new ComponenteDeInicio(queLanza, 10));
        Services.AddSingleton(new ComponenteDeInicio(typeof(SondaDeInicio), 20));
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddSingleton<IAlertaOperativa>(new AlertaMudaDeInicio());

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } });

        cut.WaitForAssertion(() => cut.FindAll("[data-limite-errores]").Should().HaveCount(1, "solo el componente caído se sustituye por el aviso de región"));
        cut.FindAll(".sonda-de-inicio").Should().ContainSingle("el componente siguiente sigue pintado");
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("el resto del Inicio sigue pintado");
    }

    [Fact]
    public void Con_el_circuito_sin_conectar_el_Inicio_no_monta_los_componentes_registrados()
    {
        var avisos = new AvisosDePrueba(AvisoPendiente());
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        Services.AddLogging();
        Services.AddSingleton(new ComponenteDeInicio(typeof(AvisoContratoNuevoAlInicio), 100));

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } }, rol: Roles.Administrador, interactivo: false);

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("control positivo: el Inicio se pintó");
        avisos.Lecturas.Should().Be(0, "Inicio se prerenderiza: el componente no lee ni pinta un Modal sin botones vivos");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }
    [Fact]
    public void Sin_componentes_registrados_el_Inicio_no_pinta_nada_mas()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } });

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty("control positivo: el Inicio se pintó");
        cut.FindAll("[data-limite-errores]").Should().BeEmpty();
    }

    [Fact]
    public void Los_componentes_registrados_se_pintan_de_menor_a_mayor_Orden_y_a_igual_Orden_en_el_de_registro()
    {
        Services.AddSingleton(new ComponenteDeInicio(typeof(SondaDeInicio), 20));
        Services.AddSingleton(new ComponenteDeInicio(typeof(OtraSondaDeInicio), 5));
        Services.AddSingleton(new ComponenteDeInicio(typeof(TerceraSondaDeInicio), 20));

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } });

        cut.FindAll(".sonda-de-inicio, .otra-sonda-de-inicio, .tercera-sonda-de-inicio").Select(e => e.ClassList.First())
            .Should().Equal("otra-sonda-de-inicio", "sonda-de-inicio", "tercera-sonda-de-inicio");
    }

    private sealed class SondaQueLanzaTrasUnAwait : ComponentBase
    {
        protected override async Task OnInitializedAsync()
        {
            await Task.Yield();
            throw new InvalidOperationException("componente caído tras un await (simulado)");
        }
    }

    private sealed class TerceraSondaDeInicio : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder b)
        {
            b.OpenElement(0, "p");
            b.AddAttribute(1, "class", "tercera-sonda-de-inicio");
            b.CloseElement();
        }
    }
    private sealed class OtraSondaDeInicio : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder b)
        {
            b.OpenElement(0, "p");
            b.AddAttribute(1, "class", "otra-sonda-de-inicio");
            b.CloseElement();
        }
    }

    private sealed class AlertaMudaDeInicio : IAlertaOperativa
    {
        public List<Exception> Capturadas { get; } = [];
        public List<(Exception Excepcion, string Codigo)> CapturadasSinMensaje { get; } = [];
        public List<string> Mensajes { get; } = [];
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) => Mensajes.Add(mensaje);
        public void CapturarExcepcion(Exception excepcion) => Capturadas.Add(excepcion);
        public void CapturarExcepcionSinMensaje(Exception excepcion, string codigo) =>
            CapturadasSinMensaje.Add((excepcion, codigo));
        public void DejarMigaDePan(string mensaje) => Mensajes.Add(mensaje);
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();
        private sealed class Nada : IDisposable { public void Dispose() { } }
    }
    // ------------------------------------------------ anillo: sin datos y bloqueos (P2.4)

    [Theory]
    [InlineData(true, "No hay requisitos exigibles")]
    [InlineData(false, "Falta conocer el total")]
    public void Con_trabajo_pendiente_y_sin_porcentaje_se_conserva_el_motivo_sin_pintar_un_guion(bool totalConocido, string detalle)
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 1, ExigiblesDeInicio = totalConocido ? new(0, 0) : null },
            Items = [Item("pendiente", TipoItemBandeja.RevisionIa, Guid.NewGuid(), "Empresa")]
        }, rol: Roles.GestorCae);

        cut.FindAll(".dashboard-resumen-tarjeta-anillo [data-pieza=anillo]").Should().BeEmpty();
        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("Hay pendientes");
        cut.Find(".dashboard-resumen-anillo-titulo").HasAttribute("aria-hidden").Should().BeFalse();
        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Should().Contain(detalle);
    }

    [Theory]
    [InlineData("cola")]
    [InlineData("centro")]
    [InlineData("empresa")]
    [InlineData("plataforma")]
    [InlineData("rechazada")]
    [InlineData("bloqueo")]
    [InlineData("urgente")]
    public void Con_pendientes_el_anillo_no_presenta_un_cien_por_cien(string origen)
    {
        var kpis = KpisACero() with
        {
            TrabajadoresActivos = origen == "empresa" ? 0 : 1,
            DocumentosVigentes = origen == "empresa" ? 0 : 1,
            TasaCumplimientoDocumental = 100,
            ExigiblesDeInicio = new(1, 1),
            TienePendientesDocumentales = origen is "centro" or "empresa",
            TrabajadoresBloqueados = origen == "bloqueo" ? 1 : 0,
            DocumentosUrgentes = origen == "urgente" ? 1 : 0
        };
        var mediador = new MediadorDeInicio
        {
            Kpis = kpis,
            Items = origen == "cola" ? [Item("pendiente", TipoItemBandeja.RevisionIa, Guid.NewGuid(), "Empresa")] : [],
            Plataformas = origen is "plataforma" or "rechazada"
                ? [new PendientePorPlataformaDto(Guid.NewGuid(), "Dokify", origen == "plataforma" ? 1 : 0, origen == "rechazada" ? 1 : 0)] : []
        };

        var cut = Renderizar(mediador, rol: origen == "empresa" ? Roles.Consulta : Roles.GestorCae);

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("Hay pendientes");
        cut.Find(".dashboard-resumen-anillo-titulo").HasAttribute("aria-hidden").Should().BeFalse();
        cut.FindAll(".dashboard-resumen-tarjeta-anillo [data-pieza=anillo]").Should().BeEmpty();
        cut.Find(".dashboard-resumen").TextContent.Should().NotContain("100%");
        cut.Find(".dashboard-resumen").InnerHtml.Should().NotContain("100% de cumplimiento");
    }

    /// <summary>
    /// Revisión 1:1 del 2026-11-09 (Tenant beneficiario autónomo y Tenant con todo en verde): con la cola vacía, el cierre dice
    /// «Nada pendiente ahora mismo» y anuncia el próximo vencimiento; un documento por vencer (Próximo, el umbral «todavía no
    /// urgente» que la cola deja fuera) no puede hacer que el anillo diga «Hay pendientes» justo debajo ni esconder un 100 %
    /// que el anillo cuenta como al día.
    /// </summary>
    [Fact]
    public void Un_vencimiento_proximo_con_la_cola_vacia_no_esconde_el_cien_por_cien_ni_contradice_el_cierre()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with
            {
                TrabajadoresActivos = 1,
                DocumentosVigentes = 3,
                DocumentosProximos = 1,
                DocumentosEmpresaProximos = 1,
                TasaCumplimientoDocumental = 100,
                ExigiblesDeInicio = new(4, 4)
            },
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Recibo de cuota de autónomos", new DateOnly(2026, 11, 30), 21)
        });

        cut.Find(".inicio-cierre-texto").TextContent.Should().StartWith("Nada pendiente ahora mismo.");
        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("100% de cumplimiento documental");
        cut.Find(".dashboard-resumen").TextContent.Should().NotContain("Hay pendientes");
    }

    [Theory]
    [InlineData(2, "50% de cumplimiento documental", "Pendientes: 1")]
    [InlineData(0, "Sin datos de cumplimiento documental", "No hay requisitos exigibles")]
    [InlineData(null, "Sin datos de cumplimiento documental", "Falta conocer el total")]
    public void Un_recibido_vigente_no_basta_para_declarar_cumplimiento(int? total, string titulo, string detalle)
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with
            {
                TrabajadoresActivos = 1,
                DocumentosVigentes = 1,
                TasaCumplimientoDocumental = 100,
                ExigiblesDeInicio = total is int n ? new(n == 0 ? 0 : 1, n) : null
            }
        });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be(titulo);
        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Should().Contain(detalle);
        cut.Find(".dashboard-resumen").InnerHtml.Should().NotContain("100% de cumplimiento");
    }

    [Fact]
    public void El_anillo_anuncia_la_misma_cifra_que_muestra_en_catalan()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 1, DocumentosVigentes = 1, ExigiblesDeInicio = new(1, 2) }
        }, cultura: "ca-ES");

        var tarjeta = cut.Find(".dashboard-resumen-tarjeta-anillo");
        tarjeta.QuerySelector(".anillo-cumplimiento-leyenda")!.TextContent.Should().Be("Compliment");
        tarjeta.QuerySelector(".dashboard-resumen-anillo-titulo")!.TextContent.Should().Be("50% de compliment documental");
        tarjeta.QuerySelector(".dashboard-resumen-anillo-titulo")!.GetAttribute("aria-hidden").Should().Be("true");
        tarjeta.QuerySelector("[role=img]")!.GetAttribute("aria-label").Should().Be("50% de compliment documental");
        cut.FindAll(".rejilla-kpis-secundarios .tarjeta-metrica-etiqueta").Select(e => e.TextContent)
            .Should().Equal("Treballadors actius", "Centres / plataformes", "Vigents", "Visites programades");
    }

    [Fact]
    public void Si_el_redondeo_oculta_un_requisito_pendiente_el_anillo_enseña_el_recuento_exacto()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 1, DocumentosVigentes = 1, ExigiblesDeInicio = new(200, 201) }
        });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("Hay pendientes");
        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Should().Contain("200 de 201").And.Contain("Pendientes: 1");
        cut.Find(".dashboard-resumen").InnerHtml.Should().NotContain("100% de cumplimiento");
    }

    [Fact]
    public void Sin_pendientes_el_anillo_conserva_el_cien_por_cien_real()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 1, DocumentosVigentes = 1, TasaCumplimientoDocumental = 100, ExigiblesDeInicio = new(1, 1) }
        });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("100% de cumplimiento documental");
        cut.FindAll(".dashboard-resumen-tarjeta-anillo [data-pieza=anillo]").Should().ContainSingle();
    }

    /// <summary>
    /// Con trabajadores pero sin documentos de Trabajador ni documentación exigida por
    /// los Centros de Trabajo, la consulta devuelve 100 (nada que medir) y SinDatos: el
    /// anillo no puede afirmar «100 % de cumplimiento», que se lee como «al día».
    /// </summary>
    [Fact]
    public void Sin_datos_que_medir_el_anillo_no_afirma_un_cien_por_cien_de_cumplimiento()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 3, TasaCumplimientoDocumental = 100, SinDatos = true }
        });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("Sin datos de cumplimiento documental");
        cut.Find(".dashboard-resumen-anillo-titulo").GetAttribute("aria-hidden").Should().Be("true");
        cut.Find(".dashboard-resumen-tarjeta-anillo [role=img]").GetAttribute("aria-label").Should().Be("Sin datos de cumplimiento documental");
        cut.Find(".dashboard-resumen").TextContent.Should().NotContain("100%");
    }

    /// <summary>
    /// Decisión del propietario, 2026-10-09: sin ningún documento y con documentación exigida por los Centros de Trabajo,
    /// el anillo dice 0 % y de cuántos, no «100 %» ni «0 de 0 documentos al día».
    /// </summary>
    [Fact]
    public void Sin_documentos_y_con_documentacion_exigida_el_anillo_dice_cero_y_cuantos_se_exigen()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with { TrabajadoresActivos = 8, Centros = 3, CumplimientoExigido = new(0, 19), ParesExigidosSinDocumento = 19, ExigiblesDeInicio = new(0, 19) }
        });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("0% de cumplimiento documental");
        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Trim()
            .Should().Be("0 de 19 requisitos de trabajador y empresa al día. Pendientes: 19.");
        cut.Find(".dashboard-resumen").TextContent.Should().NotContain("100%").And.NotContain("0 de 0");
    }

    [Fact]
    public void Con_centros_de_trabajo_con_bloqueo_de_la_plataforma_el_anillo_declara_que_el_porcentaje_no_mide_el_acceso()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { CentrosBloqueados = 2 } });

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("91% de cumplimiento documental");
        cut.Find(".dashboard-resumen-anillo-bloqueo").TextContent.Should()
            .Be("2 Centros de Trabajo con bloqueo de la plataforma CAE del Cliente: el porcentaje cuenta documentos, no acceso.");
    }

    /// <summary>
    /// «Bloqueado» es un estado del Trabajador (2026-10-03): el anillo cuenta Trabajadores bloqueados (regla de acceso por Centro),
    /// y lo dice aparte del bloqueo de la plataforma CAE de un Centro (D-7), sin mezclar los dos.
    /// </summary>
    [Fact]
    public void Con_trabajadores_bloqueados_el_anillo_los_cuenta_aparte_de_los_centros_de_la_plataforma()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { TrabajadoresBloqueados = 3 } });

        cut.FindAll(".dashboard-resumen-anillo-bloqueo").Select(e => e.TextContent).Should().Equal(
            "3 Trabajadores bloqueados: el porcentaje cuenta documentos, no acceso.");
    }

    [Fact]
    public void Con_trabajadores_bloqueados_y_un_centro_de_la_plataforma_bloqueado_salen_los_dos_avisos()
    {
        var conAmbos = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { TrabajadoresBloqueados = 1, CentrosBloqueados = 1 } });
        conAmbos.FindAll(".dashboard-resumen-anillo-bloqueo").Select(e => e.TextContent).Should().Equal(
            "1 Trabajador bloqueado: el porcentaje cuenta documentos, no acceso.",
            "1 Centro de Trabajo con bloqueo de la plataforma CAE del Cliente: el porcentaje cuenta documentos, no acceso.");
    }

    [Fact]
    public void Sin_centros_de_trabajo_bloqueados_no_hay_aviso_de_bloqueo_junto_al_anillo()
    {
        var cut = Renderizar(new MediadorDeInicio());

        cut.Find(".dashboard-resumen-anillo-titulo").TextContent.Should().Be("91% de cumplimiento documental");
        cut.FindAll(".dashboard-resumen-anillo-bloqueo").Should().BeEmpty();
    }

    [Fact]
    public void Con_cifras_a_cero_pero_una_visita_por_delante_no_se_esconde_el_panel()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero(),
            Visitas =
            [
                new VisitaListaDto(Guid.NewGuid(), CentroNorte, "Centro Norte", Refrielectric, "Refrielectric S.A.",
                    Guid.NewGuid(), "Montajes Ebro", new DateOnly(2026, 8, 18), new DateOnly(2026, 8, 20), 6,
                    DocumentacionCompleta: false, NotificadoCliente: false,
                    CaeManager.Domain.Visitas.OrigenVisita.Plataforma, CaeManager.Domain.Visitas.NivelUrgenciaVisita.Critica)
            ]
        });

        cut.Markup.Should().NotContain("Pon en marcha tu organización",
            "decir «no hay datos» sobre un contexto que tiene una visita sería peor que los ceros");
    }

    [Theory]
    [InlineData("es-ES", -10, "en curso desde el")]
    [InlineData("es-ES", 0, "en curso desde el")]
    [InlineData("es-ES", 5, "próxima el")]
    [InlineData("ca-ES", 0, "en curs des del")]
    [InlineData("ca-ES", 5, "propera el")]
    public void La_pista_de_Visitas_no_llama_proxima_a_una_que_ya_empezo(string cultura, int diasDesdeHoy, string esperado)
    {
        var inicio = CaeManager.Domain.Common.DiaDeNegocio.Hoy().AddDays(diasDesdeHoy);
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero(),
            Visitas =
            [
                new VisitaListaDto(Guid.NewGuid(), CentroNorte, "Centro Norte", Refrielectric, "Refrielectric S.A.",
                    Guid.NewGuid(), "Montajes Ebro", inicio, inicio.AddDays(20), 6,
                    DocumentacionCompleta: false, NotificadoCliente: false,
                    CaeManager.Domain.Visitas.OrigenVisita.Plataforma, CaeManager.Domain.Visitas.NivelUrgenciaVisita.Critica)
            ]
        }, cultura: cultura);

        cut.WaitForAssertion(() => cut.Find("a[href='/visitas'] .tarjeta-metrica-pista")
            .TextContent.Should().Be($"{esperado} {inicio:dd/MM}"));
    }

    // ----------------- pantalla al entrar: Inicio, con la cartera en el contexto propio (D-2 retirado)

    private static readonly Guid OrigenOperador = Guid.NewGuid();
    private static readonly Guid PropietarioConCartera = Guid.NewGuid();
    private static readonly Guid PropietarioSinCartera = Guid.NewGuid();

    private static IReadOnlyList<ClienteAutorizadoDto> OrigenYDosPropietarios() =>
    [
        new(OrigenOperador, "Operador CAE de prueba", EsOrigen: true),
        new(PropietarioConCartera, "Laboratorios Dexter", EsOrigen: false),
        new(PropietarioSinCartera, "Cervezas Duff Ibérica", EsOrigen: false),
    ];

    private static MediadorDeInicio SinCarteraAqui(bool carteraEnOtroTenant) => new()
    {
        Kpis = KpisACero() with { SinCarteraAsignada = true },
        Autorizados = OrigenYDosPropietarios(),
        CarteraPorTenant = new Dictionary<Guid, bool> { [PropietarioConCartera] = carteraEnOtroTenant },
    };

    private string UrlActual => Services.GetRequiredService<NavigationManager>().Uri;

    private int _entradasDeHistorialAntesDeInicio;

    /// <summary>
    /// Navegaciones que hizo Inicio desde que se montó (la navegación previa a la ruta
    /// de prueba no cuenta). Quitar la marca con history.replaceState NO navega: no
    /// hay LocationChanged, que es lo que cerraba el selector de empresa y pisaba el
    /// envío de su formulario.
    /// </summary>
    private int NavegacionesDeInicio =>
        ((BunitNavigationManager)Services.GetRequiredService<NavigationManager>()).History.Count
        - _entradasDeHistorialAntesDeInicio;

    private void VerificarMarcaQuitadaSinNavegar(IRenderedComponent<Inicio> cut)
    {
        cut.WaitForAssertion(() => _moduloMarca.VerifyInvoke("quitarMarca", calledTimes: 1));
        var llamada = _moduloMarca.Invocations["quitarMarca"].Single();
        llamada.Arguments.Should().Equal("desde", "login");
        NavegacionesDeInicio.Should().Be(0, "quitar la marca no puede pasar por el NavigationManager: un LocationChanged tardío cierra el selector de empresa");
    }

    /// <summary>
    /// Decisión del propietario, 2026-10-21: la pantalla al entrar es Inicio, también
    /// para el Gestor CAE de un Operador CAE externo (D-2, que lo llevaba a Mi trabajo,
    /// queda retirado). En el Tenant de origen del Operador CAE no tiene cartera —su
    /// cartera vive en los Tenants propietarios que opera—, así que Inicio enseña esa
    /// cartera en vez de saltar o de decir «sin cartera».
    /// </summary>
    [Fact]
    public void Tras_iniciar_sesion_en_el_Tenant_de_origen_con_cartera_en_otro_Tenant_se_queda_en_Inicio_y_ensena_la_cartera()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), ruta: "/?desde=login");

        cut.Find("[data-inicio-cartera] h2").TextContent.Should().Be("Tu cartera");
        cut.FindAll("[data-empresa-gestionada]").Select(f => f.GetAttribute("data-empresa-gestionada"))
            .Should().Equal([PropietarioConCartera.ToString()],
                "solo las Empresas gestionadas con Asignación de Cartera, ni el Tenant de origen ni las que no tiene");
        cut.Markup.Should().NotContain("Sin cartera",
            "no se afirma que no tiene cartera a quien la tiene en otro Tenant propietario");
        VerificarMarcaQuitadaSinNavegar(cut);
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
    }

    /// <summary>
    /// Pulsar «Inicio» en el menú (sin la marca) da lo mismo que entrar: la cartera,
    /// con la salida a Mi trabajo para la cola de todas las Empresas gestionadas.
    /// </summary>
    [Fact]
    public void Pulsar_Inicio_en_el_Tenant_de_origen_ensena_la_cartera_con_la_salida_a_Mi_trabajo()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), ruta: "/");

        cut.Find("[data-inicio-cartera] a[href='/mi-trabajo']").TextContent.Should().Contain("Mi trabajo");
        cut.FindAll(".estado-vacio").Should().BeEmpty();
        NavegacionesDeInicio.Should().Be(0);
    }

    /// <summary>
    /// «Entrar» cambia de contexto por la misma puerta que el selector de la cabecera:
    /// POST con antiforgery a /cuenta/cliente-activo, que revalida el Tenant en el
    /// servidor. Inicio no lee nada del otro Tenant por su cuenta.
    /// </summary>
    [Theory]
    [InlineData("es-ES", "Entrar", "Entrar en Laboratorios Dexter (cambiar de contexto)")]
    [InlineData("ca-ES", "Accedir", "Accedir a Laboratorios Dexter (canviar de context)")]
    public void Entrar_en_una_Empresa_gestionada_es_el_POST_revalidado_de_cambio_de_contexto(
        string cultura, string textoVisible, string nombreAccesible)
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), cultura: cultura);

        var formulario = cut.Find($"[data-empresa-gestionada='{PropietarioConCartera}'] form");
        formulario.GetAttribute("method").Should().Be("post");
        formulario.GetAttribute("action").Should().Be("/cuenta/cliente-activo");
        formulario.QuerySelector("input[name=tenantId]")!.GetAttribute("value").Should().Be(PropietarioConCartera.ToString());
        formulario.QuerySelector("input[name=returnUrl]")!.GetAttribute("value").Should().Be("/");
        formulario.QuerySelector("input[name=__RequestVerificationToken]").Should().NotBeNull();

        var boton = formulario.QuerySelector("button")!;
        boton.TextContent.Trim().Should().Be(textoVisible);
        boton.GetAttribute("aria-label").Should().StartWith(textoVisible)
            .And.Be(nombreAccesible, "cada fila debe identificar la Empresa gestionada a la que se entra");
        boton.GetAttribute("title").Should().Be(nombreAccesible);
    }

    /// <summary>El Coordinador CAE de un Operador CAE externo también entra a Inicio y ve ahí la cartera.</summary>
    [Fact]
    public void El_Coordinador_CAE_en_el_Tenant_de_origen_tambien_ve_la_cartera()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), rol: Roles.CoordinadorCae, ruta: "/?desde=login");

        cut.FindAll("[data-empresa-gestionada]").Should().ContainSingle();
        cut.FindAll(".estado-vacio").Should().BeEmpty();
        VerificarMarcaQuitadaSinNavegar(cut);
    }

    /// <summary>
    /// Las cifras de cabecera suman las Empresas gestionadas de la fila, y las filas
    /// empiezan por lo que impide el acceso (Trabajadores bloqueados, luego Centros de
    /// Trabajo con bloqueo, en columnas separadas), luego lo vencido.
    /// </summary>
    [Fact]
    public void La_cartera_suma_sus_Empresas_gestionadas_y_ordena_primero_las_que_tienen_bloqueos()
    {
        var mediador = new MediadorDeInicio
        {
            Kpis = KpisACero() with { SinCarteraAsignada = true },
            Autorizados = OrigenYDosPropietarios(),
            CarteraPorTenant = new Dictionary<Guid, bool> { [PropietarioConCartera] = true, [PropietarioSinCartera] = true },
            RiesgoPorTenant = new Dictionary<Guid, ClienteRiesgoDto>
            {
                [PropietarioConCartera] = new(PropietarioConCartera, "Laboratorios Dexter", DocumentosVencidos: 5,
                    DocumentosUrgentes: 2, TasaCumplimientoDocumental: 80),
                [PropietarioSinCartera] = new(PropietarioSinCartera, "Cervezas Duff Ibérica", DocumentosVencidos: 1,
                    DocumentosUrgentes: 0, TasaCumplimientoDocumental: 60, CentrosBloqueados: 1, TrabajadoresBloqueados: 2),
            },
        };

        var cut = Renderizar(mediador);

        cut.FindAll("[data-empresa-gestionada] .inicio-cartera-nombre").Select(c => c.TextContent)
            .Should().Equal("Cervezas Duff Ibérica", "Laboratorios Dexter");
        cut.Find(".inicio-cartera-meta").TextContent.Should().Be("2 Empresas gestionadas");
        cut.FindAll(".inicio-cartera-cifra dd").Select(c => c.TextContent).Should().Equal("2", "1", "6", "2");
        cut.FindAll($"[data-empresa-gestionada='{PropietarioSinCartera}'] td").Select(c => c.TextContent.Trim()).Take(6)
            .Should().Equal("Cervezas Duff Ibérica", "2", "1", "1", "0", "60%");
    }

    [Fact]
    public void Con_la_marca_de_login_y_datos_en_el_contexto_muestra_el_dashboard_y_quita_la_marca()
    {
        var cut = Renderizar(new MediadorDeInicio(), ruta: "/?desde=login");

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        // La marca es de un solo uso: recargar no repite el aterrizaje.
        VerificarMarcaQuitadaSinNavegar(cut);
    }

    /// <summary>
    /// En un Context Workspace elegido con el selector, sin cartera suya, la marca
    /// no cambia nada: el estado vacío con la salida a Mi trabajo, y la marca se
    /// consume igual (un solo uso).
    /// </summary>
    [Fact]
    public void Con_la_marca_en_un_Tenant_propietario_elegido_no_redirige_y_quita_la_marca()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), tenantActivo: PropietarioSinCartera,
            ruta: "/?desde=login");

        cut.Find(".estado-vacio a[href='/mi-trabajo']").TextContent.Should().Contain("Mi trabajo");
        VerificarMarcaQuitadaSinNavegar(cut);
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
    }

    [Fact]
    public void Con_la_marca_un_rol_que_no_puede_abrir_Mi_trabajo_se_queda_en_Inicio_y_quita_la_marca()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), rol: Roles.Consulta, ruta: "/?desde=login");

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        VerificarMarcaQuitadaSinNavegar(cut);
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
    }

    [Fact]
    public void Con_la_marca_y_sin_cartera_en_ningun_Tenant_muestra_el_vacio_sin_redirigir_y_quita_la_marca()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: false), ruta: "/?desde=login");

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        VerificarMarcaQuitadaSinNavegar(cut);
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
    }

    /// <summary>Solo el valor exacto <c>login</c> es la marca: cualquier otro ni navega ni se limpia.</summary>
    [Theory]
    [InlineData("/?desde=otro")]
    [InlineData("/?desde=LOGIN")]
    [InlineData("/?desde=")]
    public void Un_valor_de_desde_que_no_es_login_no_redirige(string ruta)
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), ruta: ruta);

        cut.Find("[data-inicio-cartera] a[href='/mi-trabajo']").TextContent.Should().Contain("Mi trabajo");
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
        _moduloMarca.VerifyNotInvoke("quitarMarca");
        NavegacionesDeInicio.Should().Be(0);
    }

    /// <summary>
    /// Sin la marca (visita por el menú) Inicio no toca la URL: ni navegación ni JS.
    /// </summary>
    [Fact]
    public void Sin_la_marca_no_hay_ni_navegacion_ni_llamada_de_limpieza()
    {
        var cut = Renderizar(new MediadorDeInicio(), ruta: "/");

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        _moduloMarca.VerifyNotInvoke("quitarMarca");
        NavegacionesDeInicio.Should().Be(0);
    }

    /// <summary>
    /// La marca se consume una vez: una recarga posterior de datos (Reintentar, cambio
    /// de Tenant) no repite la limpieza ni navega, aunque ahora haya cartera que enseñar.
    /// </summary>
    [Fact]
    public async Task Una_recarga_posterior_no_repite_la_limpieza_ni_navega()
    {
        var carteras = new Dictionary<Guid, bool> { [PropietarioConCartera] = false };
        var mediador = new MediadorDeInicio
        {
            Kpis = KpisACero() with { SinCarteraAsignada = true },
            Autorizados = OrigenYDosPropietarios(),
            CarteraPorTenant = carteras,
        };
        var cut = Renderizar(mediador, ruta: "/?desde=login");
        VerificarMarcaQuitadaSinNavegar(cut);

        carteras[PropietarioConCartera] = true;
        await cut.InvokeAsync(() => Recargar(cut));

        _moduloMarca.VerifyInvoke("quitarMarca", calledTimes: 1);
        NavegacionesDeInicio.Should().Be(0, "la recarga no puede llevar a Mi trabajo");
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
        cut.FindAll("[data-empresa-gestionada]").Should().ContainSingle("la recarga enseña la cartera que ahora sí hay");
    }

    /// <summary>
    /// La limpieza es cosmética: si el circuito ya no está o el módulo no carga, Inicio
    /// sigue pintando el dashboard sin caer en el estado de error.
    /// </summary>
    [Fact]
    public void Si_la_limpieza_de_la_marca_falla_el_dashboard_se_pinta_igual()
    {
        _moduloMarca.SetupVoid("quitarMarca", _ => true).SetException(new JSException("sin JS"));

        var cut = Renderizar(new MediadorDeInicio(), ruta: "/?desde=login");

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        cut.FindAll(".estado-vacio").Should().BeEmpty();
    }

    [Fact]
    public void Sin_cartera_en_ningun_Tenant_se_queda_en_el_estado_vacio_y_sin_la_palabra_cliente()
    {
        var mediador = SinCarteraAqui(carteraEnOtroTenant: false);
        var cut = Renderizar(mediador);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        cut.Find(".estado-vacio p").TextContent.Should().NotContainEquivalentOf("cliente",
            "contrato de lenguaje: «cliente» a secas no dice qué sentido tiene");
        cut.FindAll(".estado-vacio a[href='/mi-trabajo']").Should().BeEmpty();
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
        mediador.PeticionesVision.Should().Be(1, "se miró de verdad si había cartera en otro Tenant");
    }

    // D-15 (residuo): al propio Coordinador CAE no se le dice «pide a tu Coordinador CAE».
    [Fact]
    public void Sin_cartera_al_Coordinador_CAE_no_se_le_remite_a_su_propio_rol_y_al_Gestor_CAE_si()
    {
        var delCoordinador = Renderizar(SinCarteraAqui(carteraEnOtroTenant: false), rol: Roles.CoordinadorCae);
        var texto = delCoordinador.Find(".estado-vacio p").TextContent;
        texto.Should().Contain("Gestores CAE de tu equipo").And.NotContain("Pide a tu");
        delCoordinador.Find(".estado-vacio a[data-enlace=usuarios]").GetAttribute("href").Should().Be("/usuarios");
        delCoordinador.Dispose();
    }

    [Fact]
    public void Sin_cartera_al_Gestor_CAE_se_le_sigue_remitiendo_a_su_Coordinador_CAE()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: false), rol: Roles.GestorCae);

        cut.Find(".estado-vacio p").TextContent.Should().Contain("Pide a tu Coordinador CAE");
        cut.FindAll(".estado-vacio a[data-enlace=usuarios]").Should().BeEmpty("el Gestor CAE no asigna cartera");
    }

    [Theory]
    [InlineData("es-ES", "cambia de organización con el selector de arriba a la izquierda", "Pídela a tu Coordinador CAE")]
    [InlineData("ca-ES", "canvia d'organització amb el selector de dalt a l'esquerra", "Demana-la al teu Coordinador CAE")]
    public void El_aviso_de_Alertas_indica_como_cambiar_de_organizacion_y_como_pedir_la_asignacion(
        string cultura, string selector, string solicitud)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediadorDeInicio());

        // Alertas usa el aviso compartido sin la descripción propia que le pasa Inicio.
        var aviso = Render<AvisoSinAsignacionCartera>();

        aviso.Find("[data-estado=sin-asignacion-cartera] p").TextContent.Should().Contain(selector).And.Contain(solicitud);
    }

    /// <summary>
    /// En un Context Workspace elegido con el selector no se redirige: el usuario
    /// acaba de pedir ver este Tenant, y el selector vuelve a la página en la que
    /// estaba. Se le dice que aquí no tiene cartera y se le da la salida.
    /// </summary>
    [Fact]
    public void En_un_Tenant_propietario_sin_cartera_suya_no_redirige_y_ofrece_ir_a_Mi_trabajo()
    {
        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), tenantActivo: PropietarioSinCartera);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera en este contexto");
        cut.Find(".estado-vacio a[href='/mi-trabajo']").TextContent.Should().Contain("Mi trabajo");
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
    }

    [Fact]
    public void Con_Mi_trabajo_oculto_un_Tenant_sin_cartera_suya_remite_al_selector()
    {
        Services.AddSingleton<Microsoft.Extensions.Options.IOptions<CaeManager.Web.Components.Layout.MiTrabajoOptions>>(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Web.Components.Layout.MiTrabajoOptions { Oculto = true }));

        var cut = Renderizar(SinCarteraAqui(carteraEnOtroTenant: true), tenantActivo: PropietarioSinCartera);

        cut.Find(".estado-vacio").TextContent.Should().Contain("Sin cartera en este contexto").And.Contain("selector de organización")
            .And.NotContain("Mi trabajo");
    }

    /// <summary>
    /// La cartera en el propio Tenant de origen no cuenta como «cartera en otro
    /// Tenant»: Mi trabajo no enseña el Tenant de origen, así que la salida
    /// llevaría a una pantalla sin nada suyo.
    /// </summary>
    [Fact]
    public void La_cartera_en_el_Tenant_de_origen_no_ofrece_Mi_trabajo_desde_otro_contexto()
    {
        var mediador = new MediadorDeInicio
        {
            Kpis = KpisACero() with { SinCarteraAsignada = true },
            Autorizados = OrigenYDosPropietarios(),
            CarteraPorTenant = new Dictionary<Guid, bool> { [OrigenOperador] = true },
        };
        var cut = Renderizar(mediador, tenantActivo: PropietarioSinCartera);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        cut.FindAll(".estado-vacio a[href='/mi-trabajo']").Should().BeEmpty();
        mediador.PeticionesVision.Should().Be(1);
    }

    [Fact]
    public void Con_datos_en_el_contexto_activo_no_redirige_ni_consulta_la_cartera_de_otros_Tenants()
    {
        var mediador = new MediadorDeInicio
        {
            Autorizados = OrigenYDosPropietarios(),
            CarteraPorTenant = new Dictionary<Guid, bool> { [PropietarioConCartera] = true },
        };
        var cut = Renderizar(mediador);

        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
        mediador.PeticionesAutorizados.Should().Be(0);
        mediador.PeticionesVision.Should().Be(0);
    }

    /// <summary>
    /// Mi trabajo autoriza por rol de cuenta; un rol Consulta con cartera en otro
    /// Tenant acabaría en «acceso denegado». Se queda en Inicio.
    /// </summary>
    [Fact]
    public void Un_rol_que_no_puede_abrir_Mi_trabajo_no_es_llevado_alli()
    {
        var mediador = SinCarteraAqui(carteraEnOtroTenant: true);
        var cut = Renderizar(mediador, rol: Roles.Consulta);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        UrlActual.Should().NotEndWith(Inicio.RutaMiTrabajo);
        mediador.PeticionesAutorizados.Should().Be(0);
    }

    [Fact]
    public void Sin_ningun_Tenant_ademas_del_de_origen_no_pide_la_vision_de_cartera()
    {
        var mediador = new MediadorDeInicio { Kpis = KpisACero() with { SinCarteraAsignada = true } };
        var cut = Renderizar(mediador);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        mediador.PeticionesAutorizados.Should().Be(1);
        mediador.PeticionesVision.Should().Be(0, "sin otro Tenant autorizado no hay cartera fuera que buscar");
    }

    // P0-9a (FS-06): un Gestor CAE recién dado de alta, sin cartera en ningún
    // Tenant propietario, tenía un estado vacío sin salida. Ahora ofrece lo
    // mismo que Mi trabajo: «Añadir a mi cartera» si hay Empresas que pedir.

    [Fact]
    public void Sin_cartera_y_con_Empresas_que_pedir_ofrece_anadir_a_mi_cartera()
    {
        var mediador = new MediadorDeInicio
        {
            Kpis = KpisACero() with { SinCarteraAsignada = true },
            Candidatos = [new CandidatoIncorporacionCarteraDto(Guid.NewGuid(), "Refrielectric", null)],
        };
        var cut = Renderizar(mediador);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        cut.Find(".estado-vacio button").TextContent.Should().Contain("Añadir a mi cartera");
    }

    [Fact]
    public void Sin_cartera_y_sin_Empresas_que_pedir_no_ofrece_boton()
    {
        var mediador = new MediadorDeInicio { Kpis = KpisACero() with { SinCarteraAsignada = true } };
        var cut = Renderizar(mediador);

        cut.Find(".estado-vacio h3").TextContent.Should().Be("Sin cartera asignada");
        cut.FindAll(".estado-vacio button").Should().BeEmpty();
    }

    // ------------------------------------------------------------ cabecera

    [Fact]
    public void La_cabecera_lleva_el_antetitulo_el_saludo_y_la_fecha_de_hoy()
    {
        var cut = Renderizar(new MediadorDeInicio());

        cut.Find(".cabecera-pagina-kicker").TextContent.Trim().Should().Be("Inicio");
        cut.Find("h1.titulo-pagina").TextContent.Trim().Should().StartWith("Buen");
        cut.Find(".inicio-fecha").TextContent.Trim().Should().Be(
            FechaEsperada(),
            "el mockup pone la fecha de hoy junto al saludo, con el día de la semana en español y la inicial en mayúscula");
    }

    /// <summary>
    /// El mockup promete «Recuentos calculados en tiempo real». Esta pantalla
    /// lee una vez al entrar y no vuelve a mirar, así que lo que se dice es la
    /// hora de esa lectura — la misma afirmación que el propio mockup hace unas
    /// secciones más abajo («Última actualización 09:12»).
    /// </summary>
    [Fact]
    public void El_indicador_de_sistema_dice_la_hora_de_la_lectura_y_no_promete_tiempo_real()
    {
        var cut = Renderizar(new MediadorDeInicio());

        var indicador = cut.Find(".inicio-indicador-sistema").TextContent.Trim();
        indicador.Should().MatchRegex(@"^Actualizado a las \d{2}:\d{2}$");
        cut.Markup.Should().NotContain("tiempo real",
            "prometer tiempo real haría que un dashboard de hace media hora pareciera de ahora");
    }

    // -------------------------------------------------- requiere atención

    /// <summary>
    /// «5 grupos · 2 bloquean acceso» del mockup, sobre los grupos que devuelve
    /// la consulta (la cola entera), no sobre los cinco que caben en pantalla.
    /// </summary>
    [Fact]
    public void La_cabecera_de_requiere_atencion_dice_cuantos_grupos_hay_y_cuantos_bloquean()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("b1", TipoItemBandeja.RequisitoPendiente, Refrielectric, "Refrielectric S.A.") with { CentroId = CentroNorte },
            Item("v1", TipoItemBandeja.Vencido, MontajesEbro, "Montajes Ebro")));

        MetaDeSeccion(cut, "Requiere atención").Should().Be("2 grupos · 1 bloquea acceso");
    }

    /// <summary>
    /// La pista del KPI «Centros / plataformas» habla de Centros (revisión 1:1 del 2026-10-21): dice los Centros de Trabajo con
    /// bloqueo de la plataforma, nunca «N trabajadores bloqueados». Los Trabajadores bloqueados siguen diciéndose bajo el anillo
    /// y en la cola («Bloquea acceso»), donde el propietario los quiere (2026-10-03).
    /// </summary>
    [Fact]
    public void La_pista_del_kpi_de_centros_cuenta_centros_bloqueados_no_trabajadores()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { CentrosBloqueados = 2, TrabajadoresBloqueados = 3 } });
        PistaDelKpi(cut, "Centros / plataformas").Should().Be("2 centros con trabajadores bloqueados");
    }

    [Fact]
    public void La_pista_del_kpi_de_centros_concuerda_en_singular()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { CentrosBloqueados = 1 } });
        PistaDelKpi(cut, "Centros / plataformas").Should().Be("1 centro con trabajadores bloqueados");
    }

    [Fact]
    public void Sin_centros_bloqueados_el_kpi_de_centros_no_lleva_pista_aunque_haya_trabajadores_bloqueados()
    {
        var cut = Renderizar(new MediadorDeInicio { Kpis = new MediadorDeInicio().Kpis with { CentrosBloqueados = 0, TrabajadoresBloqueados = 3 } });
        PistaDelKpi(cut, "Centros / plataformas").Should().BeNull();
    }

    [Fact]
    public void El_anillo_incluye_lo_que_falta_y_Vigentes_conserva_su_recuento_sin_desglosar_la_tasa()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = KpisACero() with
            {
                TrabajadoresActivos = 3,
                Centros = 1,
                DocumentosVigentes = 1,
                DocumentosProximos = 1,
                TasaCumplimientoDocumental = 67,
                CumplimientoExigido = new(2, 3),
                ExigiblesDeInicio = new(2, 3)
            }
        });

        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Trim().Should().StartWith("2 de 3 requisitos");
        PistaDelKpi(cut, "Vigentes").Should().BeNull();
        DestinoDelKpi(cut, "Vigentes").Should().Be("/documentos?estado=Vigente");
    }

    [Fact]
    public void El_anillo_incluye_el_requisito_que_falta_y_el_recuento_de_recibidos_conserva_su_desglose()
    {
        var kpis = KpisACero() with
        {
            TrabajadoresActivos = 3,
            Centros = 1,
            DocumentosVigentes = 80,
            DocumentosVencidos = 10,
            DocumentosUrgentes = 5,
            DocumentosProximos = 10,
            DocumentosSinConfirmar = 17,
            DocumentosSinCaducidad = 10,
            ExigiblesDeInicio = new(105, 133)
        };
        var cut = Renderizar(new MediadorDeInicio { Kpis = kpis });

        kpis.Recibidos.Should().Be(new FraccionCumplimiento(105, 132));
        (kpis.Recibidos.AlDia - kpis.DocumentosVigentes).Should().Be(25);
        (kpis.Recibidos.Requeridos - kpis.Recibidos.AlDia).Should().Be(27);
        PistaDelKpi(cut, "Vigentes").Should().BeNull();
        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Trim().Should().Be("105 de 133 requisitos de trabajador y empresa al día. Pendientes: 28.");
    }

    [Theory]
    [InlineData(Roles.Cliente, 3, 3, true)]
    [InlineData(Roles.Cliente, 0, 0, false)]
    [InlineData(Roles.GestorCae, 3, 3, false)]
    // Vencido solo porque un Centro de Trabajo adelanta la fecha: /documentos filtra por la fecha propia y saldría vacía.
    [InlineData(Roles.Cliente, 1, 0, false)]
    // Solo vencidos documentos de Empresa: la lista sí los enseña.
    [InlineData(Roles.Cliente, 0, 2, true)]
    public void El_Usuario_de_Cliente_llega_a_los_documentos_vencidos_desde_el_cumplimiento(
        string rol, int vencidos, int porFechaPropia, bool aparece)
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = new MediadorDeInicio().Kpis with
            {
                DocumentosVigentes = 4,
                DocumentosVencidos = vencidos,
                DocumentosVencidosPorFechaPropia = porFechaPropia
            }
        }, rol: rol);

        cut.FindAll("a[href='/documentos?estado=Vencido'].dashboard-resumen-anillo-enlace").Should().HaveCount(aparece ? 1 : 0);
    }

    /// <summary>«Desglosar por Cliente» solo con más de un Cliente empresarial: con uno repetiría la misma cifra.</summary>
    [Theory]
    [InlineData(1, Roles.Cliente, false)]
    [InlineData(1, Roles.GestorCae, false)]
    [InlineData(2, Roles.GestorCae, true)]
    public void Desglosar_por_Cliente_solo_aparece_con_mas_de_un_Cliente_empresarial(int clientes, string rol, bool aparece)
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Kpis = new MediadorDeInicio().Kpis with { ClientesEmpresarialesEnAlcance = clientes }
        }, rol: rol);

        cut.FindAll(".dashboard-resumen-anillo-enlace").Any(a => a.TextContent.Contains("Desglosar por Cliente")).Should().Be(aparece);
    }

    /// <summary>El saludo toma el nombre de la sesión (claim de TenantClaimsPrincipalFactory) sin releer la cuenta.</summary>
    [Fact]
    public void El_saludo_lleva_el_nombre_de_pila_que_trae_la_sesion()
    {
        var cut = Renderizar(new MediadorDeInicio(), autenticacion: new AutenticacionConNombre("Ramón Ibáñez Cuesta"), rol: Roles.Cliente);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(", Ramón"));
    }

    [Fact]
    public void El_saludo_sin_nombre_en_la_sesion_usa_la_proyeccion_de_la_cuenta()
    {
        var id = Guid.NewGuid();
        var mediador = new MediadorDeInicio { NombreCuenta = new NombreCuentaDto("Ramón Ibáñez", "ramon@example.test") };
        var cut = Renderizar(mediador, autenticacion: new AutenticacionConId(id), rol: Roles.Cliente);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain(", Ramón"));
        mediador.IdNombreConsultado.Should().Be(id);
    }

    /// <summary>
    /// Issue #2001: bajo una Sesión Privilegiada cuya lectura no queda registrada, la consulta del
    /// nombre falla en cerrado. El saludo se queda sin nombre de pila y el circuito sigue vivo.
    /// </summary>
    [Fact]
    public void Si_la_lectura_privilegiada_del_nombre_no_queda_registrada_el_saludo_va_sin_nombre_y_el_circuito_sigue()
    {
        var id = Guid.NewGuid();
        var mediador = new MediadorDeInicio
        {
            NombreCuenta = new NombreCuentaDto("Ramón Ibáñez", "ramon@example.test"),
            NombreNoRegistrado = true,
        };
        var cut = Renderizar(mediador, autenticacion: new AutenticacionConId(id), rol: Roles.Cliente);

        cut.WaitForAssertion(() => mediador.IdNombreConsultado.Should().Be(id));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Trabajadores activos", "el dashboard sigue pintado"));
        cut.Markup.Should().NotContain(", Ramón");
        Renderer.UnhandledException.IsCompleted.Should().BeFalse("la excepción la absorbe el saludo, no el circuito");
    }

    private sealed class AutenticacionConId(Guid id) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, Roles.Cliente)], "prueba"))));
    }

    private sealed class AutenticacionConNombre(string nombre) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "ramon"),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, Roles.Cliente),
                new System.Security.Claims.Claim(CaeManager.Infrastructure.Identity.TenantClaimsPrincipalFactory.TipoClaimNombreCompleto, nombre)
            ], "prueba"))));
    }

    /// <summary>La cola cuenta Trabajadores bloqueados: un mismo Trabajador en dos Centros es UN Trabajador (cabecera «M bloquean acceso»).</summary>
    [Fact]
    public void La_cabecera_de_la_cola_cuenta_trabajadores_bloqueados_no_centros()
    {
        var ana = Guid.NewGuid();
        var beto = Guid.NewGuid();
        var cut = Renderizar(new MediadorDeInicio(
            Item("b1", TipoItemBandeja.RequisitoPendiente, Refrielectric, "Refrielectric S.A.")
                with
            { CentroId = CentroNorte, TrabajadorId = ana },
            Item("b2", TipoItemBandeja.RequisitoPendiente, Refrielectric, "Refrielectric S.A.")
                with
            { CentroId = CentroSur, TrabajadorId = ana },
            Item("b3", TipoItemBandeja.RequisitoPendiente, Refrielectric, "Refrielectric S.A.")
                with
            { CentroId = CentroNorte, TrabajadorId = beto }));

        MetaDeSeccion(cut, "Requiere atención").Should().Be("1 grupo · 1 bloquea acceso");
        cut.Markup.Should().Contain("Bloquea acceso");
    }

    /// <summary>
    /// P2.7: una acreditación Rechazada que bloquea su Centro (D-7) es la única
    /// causa del bloqueo — sin ningún RequisitoPendiente en la cola. Antes el
    /// grupo salía sin badge, la cabecera no lo contaba y la pista del KPI no
    /// veía el Centro cerrado, mientras Centro 360 decía «Acceso bloqueado».
    /// </summary>
    [Fact]
    public void Una_rechazada_que_bloquea_su_Centro_cuenta_como_bloqueo_arriba_en_la_tarjeta_y_en_el_kpi()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("r1", TipoItemBandeja.PlataformaRechazada, CervezasDuff, "Cervezas Duff Ibérica")
                with
            { CentroId = CentroNorte, DocumentoId = Guid.NewGuid(), TrabajadorId = Guid.NewGuid(), RechazoBloqueaCentro = true }));

        MetaDeSeccion(cut, "Requiere atención").Should().Be("1 grupo · 1 bloquea acceso");
        cut.Markup.Should().Contain("Bloquea acceso");
    }

    /// <summary>
    /// Control negativo del anterior: una Rechazada que el cálculo del Centro no
    /// cuenta como bloqueante (no aplicable a ese Centro) sigue en la cola como
    /// trabajo, pero no dice que el Centro esté cerrado.
    /// </summary>
    [Fact]
    public void Una_rechazada_que_no_bloquea_su_Centro_no_cuenta_como_bloqueo()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("r1", TipoItemBandeja.PlataformaRechazada, CervezasDuff, "Cervezas Duff Ibérica")
                with
            { CentroId = CentroNorte, DocumentoId = Guid.NewGuid() }));

        MetaDeSeccion(cut, "Requiere atención").Should().Be("1 grupo");
        cut.Markup.Should().NotContain("Bloquea acceso");
        PistaDelKpi(cut, "Centros / plataformas").Should().BeNull();
    }

    /// <summary>
    /// La salida a la cola completa estaba solo cuando el resumen se quedaba
    /// corto (más de cinco grupos). El mockup la deja siempre: aquí se ven como
    /// mucho cinco grupos y quien quiere operar de verdad va a «Mi trabajo»
    /// tanto si son tres como si son treinta.
    /// </summary>
    [Fact]
    public void La_salida_a_mi_trabajo_esta_aunque_quepan_todos_los_grupos()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.")));

        cut.FindAll("a").Should().ContainSingle(a =>
            a.GetAttribute("href") == "/bandeja" && a.TextContent.Contains("Ver todo en Mi trabajo"));
    }

    /// <summary>
    /// Mismo destino que «Mi trabajo» en el menú lateral (CatalogoMenuLateral,
    /// RutaPorContexto): con más de un Tenant autorizado es la cola agregada de toda
    /// la cartera, no la del Context Workspace activo.
    /// </summary>
    [Fact]
    public void Con_varios_Tenants_autorizados_la_salida_lleva_a_la_cola_agregada_como_el_menu()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A."))
        {
            Autorizados = OrigenYDosPropietarios(),
        });

        cut.FindAll("a").Should().ContainSingle(a =>
            a.GetAttribute("href") == Inicio.RutaMiTrabajo && a.TextContent.Contains("Ver todo en Mi trabajo"));
    }

    /// <summary>
    /// Cierre verificado (DDL-071) con la forma del mockup: tarjeta con marca de
    /// éxito, el próximo vencimiento conocido y salida al Calendario — no un
    /// párrafo suelto.
    /// </summary>
    [Fact]
    public void Sin_cola_el_cierre_es_una_tarjeta_que_dice_que_viene_despues_y_lleva_al_calendario()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Formación PRL", new DateOnly(2026, 8, 28), 12)
        });

        var cierre = cut.Find(".inicio-cierre");
        cierre.QuerySelector(".inicio-cierre-texto")!.TextContent.Trim().Should().Be(
            "Nada pendiente ahora mismo. Próximo vencimiento: Formación PRL de A. García, el 28/08/2026 (en 12 días).");
        cierre.QuerySelector(".inicio-cierre-enlace")!.GetAttribute("href").Should().Be("/calendario");

        cut.FindAll("a").Should().Contain(a => a.TextContent.Contains("Ver todo en Mi trabajo"),
            "la maqueta deja «Ver todo en Mi trabajo →» siempre visible, también con la cola vacía");
    }

    [Fact]
    public void Si_la_fecha_del_proximo_vencimiento_la_pone_un_Centro_el_cierre_lo_nombra()
    {
        var dia = new DateOnly(2026, 8, 28);
        var cut = Renderizar(new MediadorDeInicio
        {
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Formación PRL", dia, 12)
            {
                Adelanto = new(dia.AddDays(60), [new(Guid.NewGuid(), "Planta Norte", dia, Guid.NewGuid())])
            }
        });

        cut.Find(".inicio-cierre-texto").TextContent.Trim().Should().Be(
            "Nada pendiente ahora mismo. Próximo vencimiento: Formación PRL de A. García, el 28/08/2026 en Planta Norte (en 12 días).");
    }

    [Fact]
    public void Sin_cola_el_proximo_vencimiento_se_pide_una_vez_por_carga()
    {
        var sinCola = new MediadorDeInicio
        {
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Formación PRL", new DateOnly(2026, 8, 28), 12)
        };
        Renderizar(sinCola).Find(".inicio-cierre-texto").TextContent.Should().Contain("Próximo vencimiento");
        sinCola.PeticionesProximoVencimiento.Should().Be(sinCola.Bandejas).And.BeGreaterThan(0);
    }

    [Fact]
    public void Con_cola_no_se_pide_el_proximo_vencimiento()
    {
        var conCola = new MediadorDeInicio(Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A."));
        Renderizar(conCola);
        conCola.Bandejas.Should().BeGreaterThan(0, "control: la carga llegó a leer la bandeja");
        conCola.PeticionesProximoVencimiento.Should().Be(0, "con cola no se anuncia el próximo vencimiento");
    }

    [Fact]
    public void Sin_cola_ni_proximo_vencimiento_el_cierre_no_anuncia_ninguno()
    {
        var cierre = Renderizar(new MediadorDeInicio()).Find(".inicio-cierre-texto").TextContent;

        cierre.Should().StartWith("Nada pendiente ahora mismo.").And.NotContain("Próximo vencimiento");
    }

    // ------------------------------------------- reclamado y sin respuesta

    /// <summary>
    /// Mockup Inicio, estado «Sin reclamaciones»: el bloque no desaparece; conserva
    /// su cabecera y dice que ninguna de las últimas reclamaciones pasa del corte de 7 días.
    /// Una anterior al mismo titular puede seguir sin respuesta: la consulta solo mira la última.
    /// </summary>
    [Fact]
    public void Sin_reclamaciones_el_bloque_conserva_su_cabecera_y_dice_que_ninguna_pasa_del_corte()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Formación PRL", new DateOnly(2026, 8, 28), 12)
        });

        cut.FindAll("h2").Should().Contain(h => h.TextContent.Trim() == "Reclamado y sin respuesta");
        cut.Find("[data-estado='sin-reclamaciones'] .inicio-cierre-texto").TextContent.Trim().Should().Be(
            "Ninguna de las últimas reclamaciones a cada empresa lleva más de 7 días sin respuesta.");
        cut.FindAll(".dashboard-sin-respuesta-fila").Should().BeEmpty();
    }

    /// <summary>
    /// El rol Cliente no ve el bloque de reclamaciones ni su estado vacío, aunque
    /// la consulta devolviera una reclamación: no está en <c>RolesComunicaciones.LecturaReclamaciones</c>.
    /// </summary>
    [Fact]
    public void El_rol_Cliente_no_ve_el_estado_vacio_del_bloque()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            ProximoVencimiento = new ProximoVencimientoDto("A. García", "Formación PRL", new DateOnly(2026, 8, 28), 12)
        }, rol: Roles.Cliente);

        cut.FindAll("h2").Should().NotContain(h => h.TextContent.Trim() == "Reclamado y sin respuesta");
        cut.FindAll("[data-estado='sin-reclamaciones']").Should().BeEmpty();
    }

    [Fact]
    public void El_rol_Cliente_no_ve_las_reclamaciones_aunque_la_consulta_devuelva_alguna()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            SinRespuesta =
            [
                new ReclamacionSinRespuestaDto(Guid.NewGuid(), Guid.NewGuid(), AmbitoAplicacion.Cliente,
                    "Refrielectric S.A.", Guid.NewGuid(), DateTime.UtcNow.AddDays(-9), 9, 2),
            ],
        }, rol: Roles.Cliente);

        cut.FindAll(".dashboard-sin-respuesta-fila").Should().BeEmpty();
        cut.FindAll("h2").Should().NotContain(h => h.TextContent.Trim() == "Reclamado y sin respuesta");
    }

    /// <summary>
    /// Con reclamaciones pendientes, la lista sustituye al estado vacío: nunca se ven a la vez.
    /// </summary>
    [Fact]
    public void Con_reclamaciones_sin_respuesta_la_lista_sustituye_al_estado_vacio()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            SinRespuesta =
            [
                new ReclamacionSinRespuestaDto(Guid.NewGuid(), Guid.NewGuid(), AmbitoAplicacion.Cliente,
                    "Refrielectric S.A.", Guid.NewGuid(), DateTime.UtcNow.AddDays(-9), 9, 2),
            ],
        });

        cut.FindAll(".dashboard-sin-respuesta-fila").Should().HaveCount(1);
        cut.Find(".dashboard-sin-respuesta-cliente").TextContent.Should().Be("Refrielectric S.A.");
        cut.FindAll("[data-estado='sin-reclamaciones']").Should().BeEmpty();
    }

    /// <summary>
    /// «Reclamado y sin respuesta» es historial de reclamaciones (decisión 2026-11-14): lo leen los roles de
    /// <c>RolesComunicaciones.LecturaReclamaciones</c>. Consulta y el Usuario de Cliente ni lo ven ni lo preguntan al
    /// servidor, aunque el servidor devolviera alguna fila. El resto de «Requiere atención» queda como en main: la cola y el
    /// pulso del equipo llegan a todos los roles salvo Cliente, también a Consulta.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, true, true)]
    [InlineData(Roles.DireccionCae, true, true)]
    [InlineData(Roles.CoordinadorCae, true, true)]
    [InlineData(Roles.GestorCae, true, true)]
    [InlineData(Roles.Consulta, true, false)]
    [InlineData(Roles.Cliente, false, false)]
    public void Reclamado_y_sin_respuesta_solo_para_quien_lee_reclamaciones_y_el_resto_de_Requiere_atencion_no_cambia(
        string rol, bool veRequiereAtencion, bool veReclamaciones)
    {
        var mediador = new MediadorDeInicio
        {
            SinRespuesta =
            [
                new ReclamacionSinRespuestaDto(Guid.NewGuid(), Guid.NewGuid(), AmbitoAplicacion.Cliente,
                    "Refrielectric S.A.", Guid.NewGuid(), DateTime.UtcNow.AddDays(-9), 9, 2),
            ],
        };

        var cut = Renderizar(mediador, rol: rol);

        var cabeceras = cut.FindAll("h2").Select(h => h.TextContent.Trim()).ToList();

        cabeceras.Contains("Requiere atención").Should().Be(veRequiereAtencion);
        mediador.Bandejas.Should().Be(veRequiereAtencion ? 1 : 0);
        mediador.Pulsos.Should().Be(veRequiereAtencion ? 1 : 0);

        cabeceras.Contains("Reclamado y sin respuesta").Should().Be(veReclamaciones);
        cut.FindAll(".dashboard-sin-respuesta-fila").Should().HaveCount(veReclamaciones ? 1 : 0);
        cut.FindAll("[data-estado='sin-reclamaciones']").Should().BeEmpty();
        mediador.PeticionesSinRespuesta.Should().Be(veReclamaciones ? 1 : 0,
            "quien no lee reclamaciones no las pregunta: la pregunta ni sale");
    }

    // --------------------------------------------------- qué llegó sin ver

    /// <summary>
    /// El mockup dice «3 nuevos desde ayer». El corte real no es «ayer»: es la
    /// última actividad registrada del usuario, que pudo ser hace una hora o
    /// hace una semana. Se dice ese instante, que es lo que el dato sostiene.
    /// </summary>
    [Fact]
    public void El_recuento_de_lo_que_llego_sin_ver_dice_desde_cuando_cuenta()
    {
        var desde = new DateTime(2026, 8, 15, 16, 42, 0, DateTimeKind.Utc);
        var cut = Renderizar(
            new MediadorDeInicio(
                Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.") with { CreadaEnUtc = desde.AddHours(1) },
                Item("v2", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.") with { CreadaEnUtc = desde.AddHours(2) },
                Item("v3", TipoItemBandeja.Vencido, MontajesEbro, "Montajes Ebro") with { CreadaEnUtc = desde.AddHours(-5) }),
            actividad: new ActividadConAusencia(desde));

        var local = DiaDeNegocio.EnHoraPeninsular(desde);
        MetaDeSeccion(cut, "Qué llegó sin ver").Should().Be(
            $"2 nuevos desde el {local:dd/MM} a las {local:HH:mm}",
            "el tercero es anterior al corte: llegó cuando el usuario todavía estaba mirando");
    }

    [Fact]
    public void Sin_ausencia_no_hay_seccion_de_lo_que_llego_sin_ver()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.")));

        cut.Markup.Should().NotContain("Qué llegó sin ver");
    }

    // ------------------------------------------------------- próximamente

    /// <summary>
    /// El mockup sube «Ver todas las visitas» a la cabecera de la sección: la
    /// tabla muestra tres visitas como mucho, así que la salida al listado
    /// completo tiene que verse antes de recorrerla.
    /// </summary>
    [Fact]
    public void La_salida_a_visitas_esta_en_la_cabecera_de_proximamente_y_no_al_final()
    {
        var cut = Renderizar(new MediadorDeInicio
        {
            Visitas =
            [
                new VisitaListaDto(Guid.NewGuid(), CentroNorte, "Centro Norte", Refrielectric, "Refrielectric S.A.",
                    Guid.NewGuid(), "Montajes Ebro", new DateOnly(2026, 8, 18), new DateOnly(2026, 8, 20), 6,
                    DocumentacionCompleta: false, NotificadoCliente: false,
                    CaeManager.Domain.Visitas.OrigenVisita.Plataforma, CaeManager.Domain.Visitas.NivelUrgenciaVisita.Critica)
            ]
        });

        var cabecera = CabeceraDeSeccion(cut, "Próximamente");
        var enlace = cabecera.QuerySelector("a.inicio-seccion-enlace")!;
        enlace.GetAttribute("href").Should().Be("/visitas");
        enlace.TextContent.Should().Contain("Ver todas las visitas");

        cut.FindAll("a").Should().NotContain(a => a.TextContent.Contains("Ver todas en Visitas"),
            "el enlace de abajo se sustituye por el de la cabecera, no se duplica");
    }

    private static VisitaListaDto VisitaProxima(string centroNombre) =>
        new(Guid.NewGuid(), Guid.NewGuid(), centroNombre, Guid.NewGuid(), "Cliente de prueba",
            Guid.NewGuid(), "Empresa de prueba", new DateOnly(2026, 8, 18), new DateOnly(2026, 8, 20), 6,
            DocumentacionCompleta: false, NotificadoCliente: false,
            CaeManager.Domain.Visitas.OrigenVisita.Plataforma, CaeManager.Domain.Visitas.NivelUrgenciaVisita.Critica);

    private static AngleSharp.Dom.IElement[] FilasDeProximamente(IRenderedComponent<Inicio> cut) =>
        [.. cut.FindAll("table.tabla-datos tbody tr.fila-clicable")];

    /// <summary>
    /// La fila solo se operaba con ratón: un <c>&lt;tr @onclick&gt;</c> no recibe
    /// foco ni responde a Enter. El patrón de los listados es un enlace real en la
    /// celda del nombre; un <c>&lt;a href&gt;</c> es lo único que da foco, Enter y
    /// «abrir en pestaña nueva» sin JavaScript, así que se afirma el elemento y no
    /// un <c>tabindex</c>.
    /// </summary>
    [Fact]
    public void Cada_fila_de_proximamente_se_alcanza_con_el_teclado_por_un_enlace_real_en_el_nombre_del_Centro()
    {
        VisitaListaDto[] visitas = [VisitaProxima("Centro Norte"), VisitaProxima("Centro Sur")];
        var cut = Renderizar(new MediadorDeInicio { Visitas = visitas });

        var filas = FilasDeProximamente(cut);
        filas.Should().HaveCount(2);

        foreach (var (fila, visita) in filas.Zip(visitas))
        {
            var centro = visita.CentroNombre;
            var enlace = fila.QuerySelector("td.dashboard-visita-centro a.enlace-nombre-fila");
            enlace.Should().NotBeNull("sin un elemento enfocable dentro, la fila de «{0}» queda fuera del orden de tabulación", centro);
            enlace!.TextContent.Trim().Should().Be(centro, "el nombre accesible del enlace es el Centro de su fila");
            enlace.GetAttribute("href").Should().Be($"/visitas/{visita.Id}", "lleva a la página de esa Visita, no al listado");
            enlace.HasAttribute("tabindex").Should().BeFalse("un tabindex negativo lo sacaría del orden de tabulación");
        }
    }

    /// <summary>
    /// El clic en cualquier celda sigue navegando, pero el del enlace no puede
    /// llegar además a la fila: el navegador ya sigue el <c>href</c>, y con
    /// Ctrl+clic la fila movería también la pestaña actual.
    /// </summary>
    [Fact]
    public void El_clic_en_la_fila_de_proximamente_navega_y_el_del_enlace_no_navega_por_segunda_vez()
    {
        var visita = VisitaProxima("Centro Norte");
        var cut = Renderizar(new MediadorDeInicio { Visitas = [visita] });
        var navegacion = (BunitNavigationManager)Services.GetRequiredService<NavigationManager>();
        var antes = navegacion.History.Count;

        // bUnit no tiene navegador que siga el href: cuando el clic no alcanza
        // ningún manejador de Blazor —ni propio ni de la fila— lo dice lanzando
        // MissingEventHandlerException. Esa es aquí la respuesta esperada; si el
        // clic llegara a la fila, no lanzaría y el historial crecería.
        var clicEnElEnlace = () => FilasDeProximamente(cut)[0].QuerySelector("a.enlace-nombre-fila")!.Click();
        clicEnElEnlace.Should().Throw<MissingEventHandlerException>(
            "el clic del enlace no debe propagarse al manejador de la fila");
        navegacion.History.Count.Should().Be(antes,
            "el clic del enlace lo resuelve el navegador con su href; si se propaga a la fila, navega dos veces");

        FilasDeProximamente(cut)[0].QuerySelectorAll("td")[1].Click();
        navegacion.History.Count.Should().Be(antes + 1, "el clic en el resto de la fila se conserva para el ratón");
        new Uri(UrlActual).AbsolutePath.Should().Be($"/visitas/{visita.Id}");
    }

    /// <summary>
    /// La página de la Visita no admite el rol Cliente: ofrecerle la fila como enlace lo llevaría a
    /// «acceso denegado». Ve la visita, sin enlace ni clic.
    /// </summary>
    [Fact]
    public void Quien_no_puede_abrir_la_pagina_de_la_visita_la_ve_sin_enlace()
    {
        var cut = Renderizar(new MediadorDeInicio { Visitas = [VisitaProxima("Centro Norte")] }, rol: Roles.Cliente);
        var navegacion = (BunitNavigationManager)Services.GetRequiredService<NavigationManager>();
        var antes = navegacion.History.Count;

        var fila = cut.Find("td.dashboard-visita-centro").ParentElement!;
        fila.TextContent.Should().Contain("Centro Norte");
        fila.QuerySelector("a").Should().BeNull();
        fila.ClassList.Should().NotContain("fila-clicable");

        fila.QuerySelectorAll("td")[1].Click();
        navegacion.History.Count.Should().Be(antes);
    }

    // ------------------------------------------------- lo que ya existía

    /// <summary>
    /// El mockup no pinta ni el desglose del anillo ni los cuatro KPI con su
    /// destino: los omite, no los retira. Este caso los ata para que un
    /// rediseño posterior no los pierda por descuido.
    /// </summary>
    [Fact]
    public void El_anillo_y_los_cuatro_kpi_conservan_sus_cifras_y_sus_destinos()
    {
        var cut = Renderizar(new MediadorDeInicio());

        cut.Find(".dashboard-resumen-anillo-detalle").TextContent.Trim()
            .Should().Be("3.983 de 4.383 requisitos de trabajador y empresa al día. Pendientes: 400.");

        DestinoDelKpi(cut, "Trabajadores activos").Should().Be("/trabajadores");
        DestinoDelKpi(cut, "Centros / plataformas").Should().Be("/centros");
        DestinoDelKpi(cut, "Vigentes").Should().Be("/documentos?estado=Vigente");
        DestinoDelKpi(cut, "Visitas programadas").Should().Be("/visitas");
    }

    [Fact]
    public void Un_grupo_sigue_pudiendo_expandirse_y_ensenar_sus_filas()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.",
                trabajadorId: Guid.NewGuid(), trabajadorNombre: "Juan Pérez")));

        var grupo = cut.FindComponent<GrupoCola>();
        grupo.Markup.Should().NotContain("Juan Pérez", "el grupo llega plegado");

        cut.Find(".grupo-cola-cabecera").Click();

        cut.Find(".grupo-cola-contenido").TextContent.Should().Contain("Juan Pérez");
    }

    /// <summary>
    /// Decisión de producto (2026-10-16): Inicio carga SIEMPRE con todos los grupos plegados, también el primero
    /// cuando bloquea el acceso de verdad. Esa urgencia la dicen la cabecera y el badge «Bloquea acceso», no un
    /// grupo abierto de partida.
    /// </summary>
    [Fact]
    public void Todos_los_grupos_cargan_plegados_tambien_el_primero_que_bloquea_acceso()
    {
        var cut = Renderizar(new MediadorDeInicio(
            Item("b1", TipoItemBandeja.RequisitoPendiente, Refrielectric, "Refrielectric S.A.", trabajadorNombre: "Ana López")
                with
            { CentroId = CentroNorte, TrabajadorId = Guid.NewGuid() },
            Item("v1", TipoItemBandeja.Vencido, CervezasDuff, "Cervezas Duff Ibérica",
                trabajadorId: Guid.NewGuid(), trabajadorNombre: "Juan Pérez")));

        cut.Markup.Should().Contain("Bloquea acceso", "el primer grupo bloquea de verdad: es el caso que antes cargaba abierto");
        var cabeceras = cut.FindAll(".grupo-cola-cabecera");
        cabeceras.Should().NotBeEmpty();
        cabeceras.Should().OnlyContain(c => c.GetAttribute("aria-expanded") == "false");
        cut.FindAll(".grupo-cola-contenido").Should().BeEmpty();
    }

    // -------------------------------------------------------------- carreras

    /// <summary>
    /// Dos cargas en vuelo: una recarga adelanta a la inicial. La respuesta de
    /// la superada llega después y NO puede pisar el dashboard ya pintado.
    ///
    /// <para>
    /// La recarga se dispara llamando a <c>CargarAsync</c>, que es lo que hace
    /// hoy el único disparador de la pantalla (el botón «Reintentar» del estado
    /// de error). No se dispara por el botón porque desde la UI de hoy no se
    /// puede: al pulsarlo, el estado de error se apaga y el botón desaparece,
    /// así que la segunda pulsación no existe. La guarda es por tanto seguro
    /// para cuando esta pantalla gane un segundo disparador —un refresco, una
    /// recarga tras enviar una reclamación como ya tiene «Mi trabajo»—, y el
    /// caso comprueba la guarda, no el camino de usuario.
    /// </para>
    ///
    /// <para>
    /// La recarga no se espera aquí: su manejador está esperando una respuesta
    /// retenida por el test, así que <c>await</c> colgaría el caso. Se guarda la
    /// tarea y se espera al final.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Una_carga_superada_no_pisa_el_dashboard_que_pinto_la_vigente()
    {
        var mediador = new MediadorDeInicio(Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A."));
        var inicial = new TaskCompletionSource<BandejaAgrupadaDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recarga = new TaskCompletionSource<BandejaAgrupadaDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Retenidas[1] = inicial;
        mediador.Retenidas[2] = recarga;

        var cut = Renderizar(mediador);
        cut.FindAll(".esqueleto").Should().NotBeEmpty("la carga inicial sigue retenida");

        var segunda = cut.InvokeAsync(() => Recargar(cut));
        cut.WaitForState(() => mediador.Bandejas == 2);

        recarga.SetResult(ObtenerBandejaAgrupadaQueryHandler.Agrupar(
            [Item("v9", TipoItemBandeja.Vencido, MontajesEbro, "Montajes Ebro")]));
        await segunda;
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Montajes Ebro"));

        inicial.SetResult(ObtenerBandejaAgrupadaQueryHandler.Agrupar(
            [Item("v1", TipoItemBandeja.Vencido, Refrielectric, "Refrielectric S.A.")]));

        // Un resultado vacío no es una ausencia: el pulso es una consulta
        // posterior a la bandeja dentro de la MISMA carga, así que su segundo
        // envío prueba que la respuesta tardía pasó de su await y se encontró
        // con la guarda de vigencia, en vez de dar por buena una ausencia sin
        // haber mirado.
        cut.WaitForState(() => mediador.Pulsos == 2);

        cut.Markup.Should().Contain("Montajes Ebro");
        cut.Markup.Should().NotContain("Refrielectric S.A.",
            "la respuesta de la carga superada contesta a una pregunta que ya nadie hizo");
    }

    /// <summary>
    /// Al retirar la pantalla, la consulta en vuelo tiene que quedarse sin
    /// token: si viajara con <c>CancellationToken.None</c>, seguiría trabajando
    /// para nadie y su respuesta llegaría a un componente ya desmontado.
    /// </summary>
    [Fact]
    public async Task Al_retirar_la_pantalla_se_cancela_la_carga_en_vuelo()
    {
        var mediador = new MediadorDeInicio();
        var inicial = new TaskCompletionSource<BandejaAgrupadaDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.Retenidas[1] = inicial;

        var cut = Renderizar(mediador);
        cut.FindAll(".esqueleto").Should().NotBeEmpty("la carga inicial sigue retenida");

        mediador.TokensDeCarga.Should().NotBeEmpty("las consultas de la carga inicial ya salieron");
        var token = mediador.TokensDeCarga[^1];
        token.CanBeCanceled.Should().BeTrue(
            "con CancellationToken.None, retirar la pantalla no cancelaría nada");
        token.IsCancellationRequested.Should().BeFalse();

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        token.IsCancellationRequested.Should().BeTrue();

        Func<Task> llegaTarde = () => Renderer.Dispatcher.InvokeAsync(() =>
            inicial.SetResult(ObtenerBandejaAgrupadaQueryHandler.Agrupar([])));
        await llegaTarde.Should().NotThrowAsync("una respuesta tardía no puede tocar un componente ya retirado");
        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
    }

    // ---------------------------------------------------------------- ayudas

    private IRenderedComponent<Inicio> Renderizar(MediadorDeInicio mediador, ActividadUsuarioService? actividad = null,
        AuthenticationStateProvider? autenticacion = null, Guid? tenantActivo = null, string rol = Roles.GestorCae,
        string? ruta = null, bool interactivo = true, string cultura = "es-ES")
    {
        // La aplicación fija es-ES en Program.cs; aquí se fija en el flujo del
        // propio test, que es donde renderiza bUnit.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultura);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);

        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<PuertaAccesoDatos>();
        // PanelResolverItem (las filas de «Qué llegó sin ver») anida un
        // TextoFechaCopiable, que inyecta ToastService.
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped(_ => actividad ?? new ActividadSinAusencia());
        // Los estados vacíos de cartera salen de IStringLocalizer<TextosInicio>.
        Services.AddLocalization();
        // Por defecto, el Context Workspace activo es el Tenant de origen del
        // Operador CAE de estos casos.
        Services.AddScoped<ITenantActual>(_ => new TenantActivoFijo(tenantActivo ?? OrigenOperador));
        // «Entrar» del Inicio de cartera: el mismo POST con antiforgery que el selector de la cabecera.
        Services.AddSingleton<Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider>(new AntiforgeryDePrueba());

        // Cualquier rol menos Cliente: «Requiere atención» reutiliza la cola del
        // Gestor CAE y el rol Cliente no la ve.
        var autorizacion = AddAuthorization().SetAuthorized("marta");
        autorizacion.SetRoles(rol);
        // El doble de bUnit no evalúa las políticas: se le concede la de la página de la Visita a
        // los mismos roles que la conceden en Program.cs.
        if (PoliticasFichas360.RolesProyectoYVisita.Contains(rol))
            autorizacion.SetPolicies(PoliticasFichas360.Visita);

        // Registrado DESPUÉS de AddAuthorization para ganarle el registro: el de
        // bUnit responde con una tarea ya completa, así que con él no existe la
        // ventana entre «esperar a la autenticación» y «leer el token» que este
        // arnés necesita abrir.
        if (autenticacion is not null)
            Services.AddScoped(_ => autenticacion);

        // La pantalla consulta RendererInfo.IsInteractive para no consumir la
        // ausencia durante el prerenderizado (ver ActividadUsuarioService). Sin
        // declararlo, bUnit lanza MissingRendererInfoException y la carga entera
        // cae en el estado de error — un fallo del arnés que se leería como un
        // fallo del producto.
        SetRendererInfo(new RendererInfo(interactivo ? "Server" : "Static", isInteractive: interactivo));

        if (ruta is not null)
            Services.GetRequiredService<NavigationManager>().NavigateTo(ruta);

        _entradasDeHistorialAntesDeInicio =
            ((BunitNavigationManager)Services.GetRequiredService<NavigationManager>()).History.Count;

        return Render<Inicio>();
    }

    /// <summary>
    /// Vuelve a cargar la pantalla por el mismo método que el botón
    /// «Reintentar». Es privado (no es API de nadie más), así que se llama por
    /// reflexión — mismo recurso que ya usan otros casos de este proyecto para
    /// observar el estado interno de una página (ver <c>LecturaIaGen2Tests</c>).
    /// </summary>
    private static Task Recargar(IRenderedComponent<Inicio> cut) =>
        (Task)typeof(Inicio)
            .GetMethod("CargarAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cut.Instance, null)!;

    /// <summary>
    /// Dispara el saludo por el mismo camino que el renderizador —
    /// <c>OnAfterRenderAsync(firstRender: true)</c>—, que es protegido, sin
    /// esperarlo: el caso necesita la tarea en vuelo. Mismo recurso que
    /// <see cref="Recargar"/>.
    /// </summary>
    private static Task ResolverSaludo(IRenderedComponent<Inicio> cut) =>
        (Task)typeof(Inicio)
            .GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [true])!;

    /// <summary>
    /// Devuelve siempre el mismo usuario, pero puede quedarse retenida a
    /// voluntad para abrir la ventana entre el await y lo que venga después.
    /// </summary>
    private sealed class AutenticacionRetenible : AuthenticationStateProvider
    {
        private readonly AuthenticationState _estado = new(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, "marta"), new Claim(ClaimTypes.Role, Roles.GestorCae)], "Arnes")));

        private TaskCompletionSource? _retencion;

        public void Retener() => _retencion = new TaskCompletionSource();

        public void Soltar() => _retencion!.SetResult();

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            if (_retencion is { } retencion)
                await retencion.Task;

            return _estado;
        }
    }

    private static string FechaEsperada()
    {
        var texto = DiaDeNegocio.Hoy().ToString("dddd, d 'de' MMMM", CultureInfo.GetCultureInfo("es-ES"));
        return char.ToUpper(texto[0], CultureInfo.GetCultureInfo("es-ES")) + texto[1..];
    }

    private static IElement CabeceraDeSeccion(IRenderedComponent<Inicio> cut, string titulo) =>
        cut.FindAll(".inicio-seccion-cabecera")
            .Single(c => c.QuerySelector("h2")!.TextContent.Trim() == titulo);

    private static string? MetaDeSeccion(IRenderedComponent<Inicio> cut, string titulo) =>
        CabeceraDeSeccion(cut, titulo).QuerySelector(".inicio-seccion-meta")?.TextContent.Trim();

    private static IElement TarjetaKpi(IRenderedComponent<Inicio> cut, string etiqueta) =>
        cut.FindAll(".rejilla-kpis-secundarios .tarjeta-metrica")
            .Single(t => t.QuerySelector(".tarjeta-metrica-etiqueta")!.TextContent.Trim() == etiqueta);

    private static string? PistaDelKpi(IRenderedComponent<Inicio> cut, string etiqueta) =>
        TarjetaKpi(cut, etiqueta).QuerySelector(".tarjeta-metrica-pista")?.TextContent.Trim();

    private static string? DestinoDelKpi(IRenderedComponent<Inicio> cut, string etiqueta) =>
        TarjetaKpi(cut, etiqueta).GetAttribute("href");

    // ------------------------------------------------------------- dobles

    /// <summary>Sin ausencia: «Qué llegó sin ver» no se pinta, que es el caso normal.</summary>
    private sealed class ActividadSinAusencia() : ActividadUsuarioService(null!, null!, null!)
    {
        public override Task<(bool Ausente, DateTime? DesdeParaResumen)> RegistrarYEvaluarAsync(
            bool interactivo, CancellationToken cancellationToken = default) =>
            Task.FromResult((false, (DateTime?)null));
    }

    /// <summary>El usuario vuelve tras una ausencia real, con el corte en <paramref name="desdeUtc"/>.</summary>
    private sealed class ActividadConAusencia(DateTime desdeUtc) : ActividadUsuarioService(null!, null!, null!)
    {
        public override Task<(bool Ausente, DateTime? DesdeParaResumen)> RegistrarYEvaluarAsync(
            bool interactivo, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, (DateTime?)desdeUtc));
    }

    /// <summary>Token fijo para el POST de «Entrar» del Inicio de cartera.</summary>
    private sealed class AntiforgeryDePrueba : Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider
    {
        public override Microsoft.AspNetCore.Components.Forms.AntiforgeryRequestToken? GetAntiforgeryToken() =>
            new("token-de-prueba", "__RequestVerificationToken");
    }

    /// <summary>
    /// Doble de <see cref="IMediator"/> para Inicio: responde a las ocho
    /// consultas que hace la pantalla y revienta con cualquier otra. Es a
    /// propósito: si mañana la pantalla añade una novena, estos tests tienen que
    /// enterarse en vez de seguir en verde sobre un <c>default</c> silencioso.
    /// </summary>
    private sealed class MediadorDeInicio(params ItemBandejaDto[] items) : IMediator
    {
        public IReadOnlyList<EmpresaSelectorDto> Empresas { get; init; } = [];
        public IReadOnlyList<SubcontrataSelectorDto> Subcontratas { get; init; } = [];
        public int ConsultasSubcontratas { get; private set; }
        public bool FallarEmpresas { get; set; }
        public NombreCuentaDto? NombreCuenta { get; init; }
        /// <summary>La consulta del nombre falla en cerrado, como bajo una Sesión Privilegiada sin registro (#2001).</summary>
        public bool NombreNoRegistrado { get; init; }
        public Guid? IdNombreConsultado { get; private set; }
        /// <summary>
        /// Tres mil novecientos ochenta y tres al día (3.812 vigentes + 71 próximos + 100 urgentes) de cuatro mil trescientos
        /// ochenta y tres documentos: 91 %. El mockup enseñaba 3.812 de 4.383 (87 %) porque contaba solo los vigentes; desde la
        /// decisión del propietario de 2026-10-03 Próximo y Urgente también están al día (<see cref="CumplimientoDocumental"/>).
        /// </summary>
        public KpisDashboardDto Kpis { get; init; } = new(
            TrabajadoresActivos: 418, Centros: 37, DocumentosVencidos: 400, DocumentosUrgentes: 100,
            DocumentosProximos: 71, DocumentosVigentes: 3812, VisitasProgramadas: 12,
            TasaCumplimientoDocumental: 91, CumplimientoExigido: new(3983, 4383))
        { ExigiblesDeInicio = new(3983, 4383) };

        public IReadOnlyList<VisitaListaDto> Visitas { get; init; } = [];
        public IReadOnlyList<PendientePorPlataformaDto> Plataformas { get; init; } = [];
        public IReadOnlyList<ReclamacionSinRespuestaDto> SinRespuesta { get; init; } = [];
        public ProximoVencimientoDto? ProximoVencimiento { get; init; }
        public PerfilVocabularioTenant Perfil { get; init; } = PerfilVocabularioTenant.ClienteDirecto;
        public IReadOnlyList<ItemBandejaDto> Items { get; set; } = items;

        /// <summary>Tenants autorizados (<see cref="ObtenerClientesAutorizadosQuery"/>); por defecto, solo el de origen.</summary>
        public IReadOnlyList<ClienteAutorizadoDto> Autorizados { get; init; } =
            [new ClienteAutorizadoDto(OrigenOperador, "Operador CAE de prueba", EsOrigen: true)];

        /// <summary>Por Tenant autorizado: si el usuario tiene cartera en él (visión de cartera, <see cref="ObtenerKpisGlobalesQuery"/>).</summary>
        public IReadOnlyDictionary<Guid, bool> CarteraPorTenant { get; init; } = new Dictionary<Guid, bool>();

        /// <summary>Cifras de la visión de cartera por Tenant; sin entrada, todo a cero y 100 %.</summary>
        public IReadOnlyDictionary<Guid, ClienteRiesgoDto> RiesgoPorTenant { get; init; } = new Dictionary<Guid, ClienteRiesgoDto>();

        /// <summary>Cuántas veces se pidió el próximo vencimiento: solo tiene sentido con la cola vacía.</summary>
        public int PeticionesProximoVencimiento { get; private set; }
        public int PeticionesAutorizados { get; private set; }
        public int PeticionesVision { get; private set; }

        /// <summary>Token con el que viajó cada consulta, en orden de llegada — para comprobar que se cancelan al retirar la pantalla.</summary>
        public List<CancellationToken> TokensDeCarga { get; } = [];

        /// <summary>Retiene la consulta de la bandeja número N (1 = la de <c>OnInitializedAsync</c>) hasta que el test la resuelva.</summary>
        public Dictionary<int, TaskCompletionSource<BandejaAgrupadaDto>> Retenidas { get; } = [];

        public int Bandejas { get; private set; }

        /// <summary>
        /// Cuántas veces se pidió el pulso. Es una consulta POSTERIOR a la
        /// bandeja dentro de la misma carga, así que su contador dice cuántas
        /// cargas pasaron ya de ese await — la señal que necesita el caso de
        /// carreras para no dar por buena una ausencia sin haber mirado.
        /// </summary>
        public int Pulsos { get; private set; }

        /// <summary>Cuántas veces se preguntó por lo reclamado y sin respuesta (<see cref="ObtenerReclamacionesSinRespuestaQuery"/>).</summary>
        public int PeticionesSinRespuesta { get; private set; }

        /// <summary>Empresas que el Gestor CAE puede pedir añadir a su cartera (el aviso de alcance cero de FS-06).</summary>
        public IReadOnlyList<CandidatoIncorporacionCarteraDto> Candidatos { get; init; } = [];

        public InicioInboundDto? InicioInbound { get; set; }
        public Exception? FalloInicioInbound { get; set; }
        public Exception? FalloRecuentoInbound { get; set; }
        public List<ParteInicioInbound> PartesInicioInbound { get; } = [];
        public int ConsultasInicioInbound => PartesInicioInbound.Count;
        public Task<InicioInboundDto?>? InicioInboundPendiente { get; set; }
        public Task<InicioInboundDto?>? RecuentoInboundPendiente { get; set; }
        public Task? KpisPendientes { get; set; }
        public Exception? FalloKpis { get; set; }
        public CancellationToken TokenInicioInbound { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            TokensDeCarga.Add(cancellationToken);

            switch (request)
            {
                case ObtenerInicioInboundQuery inicio:
                    PartesInicioInbound.Add(inicio.Parte);
                    TokenInicioInbound = cancellationToken;
                    var esRecuento = inicio.Parte == ParteInicioInbound.DocumentosPorValidar;
                    if ((esRecuento ? RecuentoInboundPendiente : InicioInboundPendiente) is { } pendiente)
                        return (Task<TResponse>)(object)pendiente;
                    return (esRecuento ? FalloRecuentoInbound : FalloInicioInbound) is { } fallo
                        ? Task.FromException<TResponse>(fallo)
                        : Task.FromResult((TResponse)(object)InicioInbound!);
                case ObtenerNombreCuentaQuery consulta:
                    IdNombreConsultado = consulta.UsuarioId;
                    if (NombreNoRegistrado)
                        return Task.FromException<TResponse>(
                            new CaeManager.Application.Common.LecturaPrivilegiadaNoRegistradaException(nameof(ObtenerNombreCuentaQuery)));
                    return Task.FromResult((TResponse)(object?)NombreCuenta!);
                case ObtenerEmpresasParaSelectorQuery:
                    if (FallarEmpresas) throw new InvalidOperationException("Selector no disponible");
                    return Task.FromResult((TResponse)(object)Empresas);
                case ObtenerSubcontratasParaSelectorQuery:
                    ConsultasSubcontratas++;
                    return Task.FromResult((TResponse)(object)Subcontratas);
                case ObtenerPerfilVocabularioActualQuery:
                    return Task.FromResult((TResponse)(object)Perfil);
                case ObtenerKpisDashboardQuery when FalloKpis is { } falloKpis:
                    return Task.FromException<TResponse>(falloKpis);
                case ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio: true }:
                    return KpisPendientes is { } panel
                        ? panel.ContinueWith(_ => (TResponse)(object)Kpis, TaskScheduler.Default)
                        : Task.FromResult((TResponse)(object)Kpis);
                case ObtenerVisitasQuery:
                    return Task.FromResult((TResponse)(object)new ResultadoPaginado<VisitaListaDto>(
                        Visitas, Visitas.Count, 1, 3));
                case ObtenerPendientePorPlataformaQuery:
                    return Task.FromResult((TResponse)(object)Plataformas);
                case ObtenerBandejaAgrupadaQuery:
                    Bandejas++;
                    return Retenidas.TryGetValue(Bandejas, out var retenida)
                        ? Esperar<TResponse>(retenida.Task)
                        : Task.FromResult((TResponse)(object)ObtenerBandejaAgrupadaQueryHandler.Agrupar(Items));
                case ObtenerProximoVencimientoQuery:
                    PeticionesProximoVencimiento++;
                    return Task.FromResult((TResponse)(object?)ProximoVencimiento!);
                case ObtenerPulsoEquipoQuery:
                    Pulsos++;
                    return Task.FromResult((TResponse)(object)new PulsoEquipoDto(0, 0, 0, null, false));
                case ObtenerReclamacionesSinRespuestaQuery:
                    PeticionesSinRespuesta++;
                    return Task.FromResult((TResponse)(object)SinRespuesta);
                case ObtenerClientesAutorizadosQuery:
                    PeticionesAutorizados++;
                    return Task.FromResult((TResponse)(object)Autorizados);
                case ObtenerKpisGlobalesQuery:
                    PeticionesVision++;
                    return Task.FromResult((TResponse)(object)new KpisGlobalesDto(
                        Autorizados.Count, 0, 0, 0, 0, 0, 100,
                        [.. Autorizados.Select(t => (RiesgoPorTenant.GetValueOrDefault(t.TenantId)
                                ?? new ClienteRiesgoDto(t.TenantId, t.Nombre, 0, 0, 100))
                            with { SinCarteraAsignada = !CarteraPorTenant.GetValueOrDefault(t.TenantId) })]));
                case ObtenerCandidatosIncorporacionCarteraQuery:
                    return Task.FromResult((TResponse)(object)Result.Exito(Candidatos));
                default:
                    throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.");
            }
        }

        private static async Task<TResponse> Esperar<TResponse>(Task<BandejaAgrupadaDto> pendiente) =>
            (TResponse)(object)await pendiente;

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class TenantActivoFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>
    /// El token de cancelación se leía DESPUÉS de esperar a la autenticación.
    /// Si la pantalla se retiraba en esa ventana, <c>Dispose</c> ya había
    /// desechado el <c>CancellationTokenSource</c>, y leer su <c>Token</c>
    /// lanzaba <c>ObjectDisposedException</c> dentro de un
    /// <c>OnAfterRenderAsync</c> que no recoge nada: salir de Inicio mientras
    /// se resolvía el saludo dejaba un error en el circuito.
    /// </summary>
    [Fact]
    public async Task Salir_de_Inicio_mientras_se_resuelve_el_saludo_no_deja_una_excepcion_suelta()
    {
        var autenticacion = new AutenticacionRetenible();
        var cut = Renderizar(new MediadorDeInicio(), autenticacion: autenticacion);

        autenticacion.Retener();
        var saludo = ResolverSaludo(cut);

        await cut.InvokeAsync(cut.Instance.Dispose);
        autenticacion.Soltar();

        var esperar = async () => await saludo;
        await esperar.Should().NotThrowAsync(
            "la pantalla se retiró mientras se resolvía el saludo: eso se abandona, no se rompe");
    }
}
