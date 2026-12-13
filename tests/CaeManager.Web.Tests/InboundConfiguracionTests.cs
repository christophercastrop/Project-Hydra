using System.Globalization;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using CaeManager.Web.Features.Inbound.Configuracion.Gobierno;
using CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas de configuración del Tenant TCE de Inbound (pantallas 18 y 20 de la maqueta; «No aplica», la 19, vive ya en la fila del requisito y la prueba PanelRequerimientosContratoTests): rótulos, acciones, estados y
/// estados vacíos. Los datos ficticios viven solo aquí.
/// </summary>
public class InboundConfiguracionTests : BunitContext
{
    private static readonly Guid TenantConservas = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid TenantPlasticos = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private readonly ReglasFalso _reglas = new();
    private readonly GobiernoFalso _gobierno = new();
    private readonly MediadorPorFuncion _mediador;
    private Func<ObtenerConfiguracionInboundQuery, ConfiguracionInboundDto?> _leer = _ => null;
    private Func<CambiarInterruptorCadenaInboundCommand, Result> _cambiar = _ => throw new InvalidOperationException();
    private readonly PermisoGobierno _permiso = new();

    private sealed class PermisoGobierno : IAutorizacionInbound
    {
        public Task<bool> Respuesta { get; set; } = Task.FromResult(true);

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            capacidad == CapacidadInbound.GobernarInbound ? Respuesta : Task.FromResult(false);
    }

    public InboundConfiguracionTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IServicioReglasAviso>(_ => _reglas);
        Services.AddScoped<IServicioGobiernoInbound>(_ => _gobierno);
        _mediador = new MediadorPorFuncion(p => p is CambiarInterruptorCadenaInboundCommand cambio
            ? _cambiar(cambio) : _leer((ObtenerConfiguracionInboundQuery)p));
        Services.AddSingleton<ISender>(_mediador);
        Services.AddSingleton<IAutorizacionInbound>(_permiso);
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddScoped<IConfiguracionCadenasInbound, ConfiguracionCadenasInboundConBackend>();
        this.ConRolDeEscritura(Roles.Administrador);
    }

    // CampoTexto retrasa ValorChanged mientras se escribe y lo entrega al perder el foco.
    private static void Escribir<T>(IRenderedComponent<T> cut, string selector, string texto) where T : Microsoft.AspNetCore.Components.IComponent
    {
        cut.Find(selector).Input(texto);
        cut.Find(selector).Blur();
    }

    private static AngleSharp.Dom.IElement Guardar<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");

    // ---------------------------------------------------------------- Reglas de aviso (pantalla 18)

    private static ReglaAviso Regla(string nombre, bool serie = false, DisparadorAviso disparador = DisparadorAviso.Vencimiento, int dias = 30,
        bool activa = true, bool gestor = false, params string[] centros) =>
        new(Guid.NewGuid(), nombre, serie, disparador, dias, 0, disparador == DisparadorAviso.EstadoDelRequerimiento ? ["Rechazado"] : [], "lunes",
            !gestor, gestor, true, true, centros, activa, LogicaReglasAviso.Plantilla(disparador).Asunto, LogicaReglasAviso.Plantilla(disparador).Cuerpo);

    private static ReglasDeAviso ReglasEjemplo() => new("Logística Delta Sur S.A.",
        [Regla("Vencimiento a 30 días", serie: true), Regla("Rechazado o pendiente", serie: true, disparador: DisparadorAviso.EstadoDelRequerimiento, dias: 0),
         Regla("Almacén Huesca: aviso a 15 días", dias: 15, centros: "Almacén Huesca"), Regla("Incompleto: recordatorio", activa: false)],
        ["Planta Zaragoza Norte", "Almacén Plaza", "Almacén Huesca"]);

    [Fact]
    public void Las_reglas_de_aviso_sin_backend_dicen_que_no_estan_disponibles_y_no_pintan_reglas()
    {
        var cut = Render<ReglasAvisoInbound>();

        cut.Markup.Should().Contain("Reglas de aviso").And.Contain("Las reglas de aviso no están disponibles");
        cut.FindAll("[data-pieza=aviso-vista-previa]").Should().ContainSingle().Which.TextContent.Should().Be(AvisoVista);
        cut.FindAll("table").Should().BeEmpty("sin backend no se inventa ninguna regla");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Las_reglas_de_aviso_pintan_rotulos_notas_filas_y_no_dejan_eliminar_las_de_serie()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        foreach (var rotulo in new[] { "Regla", "Se envía a", "Cuándo", "Canal", "Ámbito", "Estado", "Añadir", "Todas", "Activas", "Pausadas", "De serie" })
            cut.Markup.Should().Contain(rotulo);
        cut.Find("[data-pieza=nota-firma]").TextContent.Should().Contain("Logística Delta Sur S.A. vía TALVEG").And.Contain("Nunca ve el nombre del Gestor CAE");
        cut.Find("[data-pieza=nota-tolerancia]").TextContent.Should().Contain("Vencido · en tolerancia hasta 05/12");
        cut.Markup.Should().Contain("30 días antes del vencimiento").And.Contain("Todos los Centros").And.Contain("Almacén Huesca");
        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(4);
        filas.Select(f => f.QuerySelectorAll("button").Any(b => b.TextContent.Trim() == "Eliminar")).Should().Equal(false, false, true, true);
        cut.FindAll("[role=switch]").Select(s => s.GetAttribute("aria-checked")).Should().Equal("true", "true", "true", "false");
    }

    [Fact]
    public void Las_reglas_de_aviso_se_filtran_por_texto_y_por_estado_y_enseñan_el_vacio()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.FindAll("button").First(b => b.TextContent.Contains("Pausadas")).Click();
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Incompleto: recordatorio");

        cut.FindAll("button").First(b => b.TextContent.Contains("Pausadas")).Click();
        Escribir(cut, "input[placeholder='Filtrar: regla, Centro o destinatario']", "zzz");
        cut.Find("[data-pieza=sin-coincidencias]").TextContent.Should().Contain("Ninguna regla coincide con el filtro");
    }

    [Fact]
    public async Task Pausar_una_regla_la_cambia_en_el_servicio()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = ReglasConGuardado();

        cut.Find("[role=switch][aria-label='Pausar la regla Vencimiento a 30 días']").Click();

        await cut.WaitForAssertionAsync(() => _reglas.Cambios.Should().ContainSingle().Which.Activa.Should().BeFalse());
    }

    [Fact]
    public async Task Añadir_una_regla_pide_lo_que_falta_enseña_la_vista_previa_y_guarda()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = ReglasConGuardado();

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir").Click();

        cut.Markup.Should().Contain("Añadir regla de aviso").And.Contain("Regla propia de Logística Delta Sur S.A.");
        foreach (var rotulo in new[] { "Disparador", "Umbral y repetición", "Destinatarios", "Canal", "Ámbito", "Asunto", "Cuerpo", "Variables:", "Vista previa con datos ficticios" })
            cut.Markup.Should().Contain(rotulo);
        cut.Find("[data-pieza=vista-previa]").TextContent.Should().Contain("De: Logística Delta Sur S.A. vía TALVEG").And.Contain("Montajes Moncayo S.L.")
            .And.Contain("Formación en trabajos en altura").And.NotContain("{requerimiento}");
        cut.Find("[data-pieza=vista-previa]").TextContent.Should().NotContain("Elena", "los avisos nunca llevan el nombre del Gestor CAE");
        Guardar(cut).GetAttribute("title").Should().Contain("falta: el nombre");

        Escribir(cut, "[role=dialog] input[type=text]", "Aviso a 20 días");
        Guardar(cut).HasAttribute("disabled").Should().BeFalse();
        Guardar(cut).Click();

        await cut.WaitForAssertionAsync(() => _reglas.Creadas.Should().ContainSingle());
        _reglas.Creadas.Single().Nombre.Should().Be("Aviso a 20 días");
        _reglas.Guardadas.Single().DeSerie.Should().BeFalse();
    }

    [Theory]
    [InlineData("Vencimiento a 30 días", "Días antes del vencimiento", 5, 0)]
    [InlineData("Vencimiento a 30 días", "Repetir cada cuántos días", 30, 5)]
    [InlineData("Rechazado o pendiente", "Repetir cada cuántos días", 0, 5)]
    public async Task Los_campos_de_dias_conservan_el_cero_inicial_al_teclear_y_guardan_el_entero(
        string regla, string etiqueta, int dias, int repeticion)
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = ReglasConGuardado();
        cut.Find($"button[aria-label='Editar la regla {regla}']").Click();
        var selector = $"input[aria-label='{etiqueta}']";

        await cut.Find(selector).InputAsync("05");

        var campo = cut.FindComponents<CampoTexto>().Single(c => c.FindAll(selector).Count == 1);
        campo.Instance.Valor.Should().Be("05", "si el editor devuelve «5» antes de perder el foco, CampoTexto recrea el input");
        Guardar(cut).Click();
        await cut.WaitForAssertionAsync(() => _reglas.Guardadas.Should().ContainSingle());
        var guardada = _reglas.Guardadas.Single();
        guardada.DiasUmbral.Should().Be(dias);
        guardada.RepetirCadaDias.Should().Be(repeticion);
    }

    [Fact]
    public void La_logica_de_las_reglas_dice_cuando_y_a_quien_y_pide_lo_que_falta()
    {
        LogicaReglasAviso.Cuando(Regla("a", dias: 7) with { RepetirCadaDias = 2 }).Should().Be("7 días antes del vencimiento y cada 2 días hasta que vence");
        LogicaReglasAviso.Cuando(Regla("b", dias: 0)).Should().Be("El día que vence");
        LogicaReglasAviso.Destino(Regla("c", gestor: true)).Should().Be("Gestor CAE");
        LogicaReglasAviso.Ambito(Regla("d", centros: ["A", "B"])).Should().Be("2 Centros");

        var vacio = BorradorRegla.Nuevo();
        vacio.ParaEmpresa = false;
        vacio.PorCorreo = false;
        vacio.AlIniciarSesion = false;
        LogicaReglasAviso.Faltas(vacio).Should().Contain(["el nombre", "algún destinatario", "algún canal"]);
        LogicaReglasAviso.Sustituir("{Centro} {desconocida}", "E", "Planta").Should().Be("Planta {desconocida}");
    }

    // ---------------------------------------------------------------- Gobierno de Inbound (pantalla 20)

    private static GobiernoInbound GobiernoEjemplo(bool activa = true) => new(
        "Logística Delta Sur S.A.", "Gestiones CAE Ebro S.L.", "Vigente", new DateOnly(2026, 3, 1), new DateOnly(2027, 2, 28),
        ["Conservas Moncayo Norte S.A.", "Plásticos Jalón S.A."],
        new ConvalidacionConfigurada(activa, [TenantConservas], ["trabajador/aptitud"]),
        [new TenantTceConvalidable(TenantConservas, "Conservas Moncayo Norte S.A.", "Gestionado por Gestiones CAE Ebro S.L."),
         new TenantTceConvalidable(TenantPlasticos, "Plásticos Jalón S.A.", "Gestionado por Gestiones CAE Ebro S.L.")],
        [new TipoRequisitoConvalidable("trabajador/aptitud", "Aptitud médica", "Trabajador"), new TipoRequisitoConvalidable("trabajador/epi", "Entrega de EPI", "Trabajador"),
         new TipoRequisitoConvalidable("empresa/poliza", "Póliza de responsabilidad civil", "Empresa"),
         new TipoRequisitoConvalidable("vehiculo/seguro", "Seguro", "Vehículo"), new TipoRequisitoConvalidable("empresa/seguro", "Seguro", "Empresa")],
        [new CambioGobierno(new DateTime(2026, 11, 2, 10, 5, 0), "Elena Gracia Sanz", "Activó la convalidación entre Tenants TCE con Conservas Moncayo Norte S.A. y 1 tipo de requisito.")]);

    private static readonly Guid Autor = Guid.Parse("aabbccdd-1234-4321-8765-123456abcdef");
    private static readonly DateTime Instante = new(2026, 11, 2, 10, 5, 0, DateTimeKind.Utc);

    private static ConfiguracionInboundDto Lectura(ConfiguracionInboundTenant configuracion, int? antesDeVersion = null) =>
        new(configuracion.NumeroVersion, configuracion.NumeroVersion == 0,
            [.. Enum.GetValues<CadenaInbound>().Select(c =>
                new InterruptorCadenaInboundDto(c, CambioConfiguracionInbound.CodigoDe(c), configuracion.ModoDe(c)))],
            configuracion.AltaPorCif,
            [.. configuracion.Historial.Reverse()
                .Where(c => antesDeVersion is null || c.VersionNueva < antesDeVersion)
                .Take(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial)
                .Select(c => new CambioConfiguracionInboundDto(c.VersionAnterior, c.VersionNueva, c.Ajuste,
                    c.ValorAnterior, c.ValorNuevo, c.CambiadoPorUsuarioId, c.CambiadoEnUtc))]);

    [Fact]
    public void Sin_fila_se_consultan_diez_automatizaciones_apagadas_sin_crear_configuracion()
    {
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 0.").And.Contain("valores predeterminados")
            .And.Contain("El registro automático de vencimientos está apagado. La comprobación de requisitos sigue funcionando.");
        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.FindAll("[data-pieza=cadenas] tbody td:nth-child(2)").Select(c => c.TextContent.Trim())
            .Should().Equal(Enumerable.Repeat("Apagada", 10));
        cut.Find("[data-pieza=historial-cadenas]").TextContent.Should().Contain("Todavía no se ha cambiado ningún ajuste.");
        _mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerConfiguracionInboundQuery>();
    }

    [Fact]
    public void El_modo_guardado_no_promete_reacciones_y_el_historial_muestra_los_valores_sin_identificar_al_autor()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, Autor, Instante);
        configuracion.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.Activa, Autor, Instante);
        configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, Autor, Instante);
        _leer = _ => Lectura(configuracion);

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 3.").And.Contain("ajustes guardados");
        var filas = cut.FindAll("[data-pieza=cadenas] tbody tr");
        filas[0].TextContent.Should().Contain("Solo proponer").And.Contain("Se registran vencimientos de algunos documentos. No se envían avisos.");
        filas[1].TextContent.Should().Contain("Finaliza un contrato de acceso").And.Contain("Activa");
        filas.Skip(1).Should().HaveCount(9).And.OnlyContain(f => f.TextContent.Contains("Esta automatización aún no está disponible."));
        var historial = cut.FindAll("[data-pieza=historial-cadenas] tbody tr");
        historial.Select(f => f.Children[0].TextContent).Should().Equal("3", "2", "1");
        historial[0].TextContent.Should().Contain("relaciones empresariales").And.Contain("Con aceptación previa").And.Contain("Automática");
        historial[1].Children.Select(c => c.TextContent.Trim()).Should()
            .Equal("2", "02/11/2026 11:05", "Finaliza un contrato de acceso", "Apagada", "Activa");
        historial[2].TextContent.Should().Contain("Solo proponer");
        cut.Markup.Should().NotContain(Autor.ToString()).And.NotContain("C-1").And.NotContain("SoloProponer").And.NotContain("AltaPorCif");
    }

    [Fact]
    public void Sin_capacidad_de_gobierno_la_lectura_disponible_no_ofrece_acciones()
    {
        _permiso.Respuesta = Task.FromResult(false);
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura");
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("La convalidación entre organizaciones aún no está disponible.")
            .And.NotContain("Estos ajustes no están disponibles").And.NotContain("Conservas Moncayo");
        cut.FindAll("[data-pieza=quien-gestiona], [data-pieza=convalidacion], [data-pieza=aviso-vista-previa], [role=switch], button:not([data-abrir-atajos]), input, select")
            .Should().BeEmpty();
    }

    private IRenderedComponent<GobiernoDeInbound> ConCadenas(ConfiguracionInboundTenant configuracion)
    {
        _leer = q => Lectura(configuracion, q.AntesDeVersion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, cambio.Modo, Autor, Instante);
            return Result.Exito();
        };
        return Render<GobiernoDeInbound>();
    }

    private static AngleSharp.Dom.IElement ElegirModo(IRenderedComponent<GobiernoDeInbound> cut, CadenaInbound cadena, ModoCadena modo)
    {
        var fila = $"[data-pieza=cadenas] tbody tr:nth-child({(int)cadena})";
        cut.Find($"{fila} button").Click();
        cut.Find($"{fila} select").Change(modo.ToString());
        return cut.Find($"{fila} button");
    }

    [Fact]
    public void Las_diez_cadenas_envian_los_tres_modos_con_la_version_vista_y_actualizan_el_historial()
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        var version = 0;
        foreach (var cadena in Enum.GetValues<CadenaInbound>())
        {
            foreach (var modo in new[] { ModoCadena.SoloProponer, ModoCadena.Activa, ModoCadena.Apagada })
            {
                var boton = ElegirModo(cut, cadena, modo);
                boton.TextContent.Trim().Should().Be(modo == ModoCadena.Apagada ? "Apagar automatización" : "Guardar modo");
                _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().HaveCount(version);
                boton.Click();

                _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Last()
                    .Should().Be(new CambiarInterruptorCadenaInboundCommand(cadena, modo, version));
                version++;
                var historial = cut.FindAll("[data-pieza=historial-cadenas] tbody tr");
                historial.Should().HaveCount(version);
                var fila = cut.FindAll("[data-pieza=cadenas] tbody tr")[(int)cadena - 1];
                historial[0].Children[2].TextContent.Should().Be(fila.Children[0].TextContent);
                historial[0].Children[4].TextContent.Should().Be(fila.Children[1].TextContent.Trim());
            }
        }
        _gobierno.Guardadas.Should().BeEmpty();
    }

    [Fact]
    public void Guardar_desde_una_pagina_anterior_vuelve_al_cambio_reciente()
    {
        var cut = ConCadenas(ConCambios(101));
        cut.Find("[data-pieza=historial-cadenas] button").Click();

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Single().VersionEsperada.Should().Be(101);
        cut.Find("[data-pieza=historial-cadenas] tbody td").TextContent.Should().Be("102");
        cut.Find("[data-pieza=historial-cadenas] button").TextContent.Trim().Should().Be("Ver cambios anteriores");
    }

    [Fact]
    public async Task Volver_al_mismo_modo_no_envia_comando_ni_deja_registro_aunque_se_invoque_el_boton()
    {
        var cut = ConCadenas(ConCambios(1));
        ElegirModo(cut, CadenaInbound.CierreDelDia, ModoCadena.SoloProponer);
        cut.Find("[data-pieza=cadenas] select").Change(nameof(ModoCadena.Activa));
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal));
        guardar.Instance.Deshabilitado.Should().BeTrue();

        await cut.InvokeAsync(() => guardar.Instance.OnClick.InvokeAsync());

        _mediador.Enviadas.Should().ContainSingle();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void El_conflicto_muestra_el_modo_que_gano_en_la_misma_fila_y_no_reintenta()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, ModoCadena.SoloProponer, Autor, Instante);
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
        };

        ElegirModo(cut, CadenaInbound.ContratoFinalizado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody tr:nth-child(2) td:nth-child(2)").TextContent.Should()
            .Contain("Otra persona").And.Contain("Solo proponer").And.Contain("«Activa»");
        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 1.");
        cut.FindAll("[data-pieza=cadenas] select").Should().BeEmpty();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, "revise tu acceso")]
    [InlineData(true, "Valida no está vigente")]
    public void La_denegacion_al_guardar_retira_las_acciones_y_conserva_la_lectura(bool sinLineaInbound, string aviso)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(sinLineaInbound ? ConfiguracionInboundErrores.SinLineaInbound : AutorizacionInboundErrores.SinCapacidad);

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura").And.Contain(aviso);
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select").Should().BeEmpty();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
        VolverARecientes(cut);
    }

    [Theory]
    [InlineData("Tenant.Suspendido", "solicitar la reactivación")]
    [InlineData("Comercial.Suspendido", "solicitar la reactivación")]
    [InlineData("Comercial.SoloLectura", "pago pendiente")]
    [InlineData("Autorizacion.SoloLectura", "Tu rol solo permite consultar", true)]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura", "Esta sesión privilegiada es de solo lectura", true)]
    [InlineData("Autorizacion.ComandoInboundSinLineaInbound", "Valida no está vigente", true)]
    public void El_rechazo_previo_al_guardado_explica_como_salir_sin_exponer_el_error(string codigo, string aviso, bool ofreceRecientes = false)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(Error.Crear(codigo, "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Solo lectura").And.Contain(aviso)
            .And.NotContain("Administrador").And.NotContain("Detalle interno");
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select").Should().BeEmpty();
        if (ofreceRecientes) VolverARecientes(cut);
    }

    private void VolverARecientes(IRenderedComponent<GobiernoDeInbound> cut)
    {
        var recientes = cut.Find("[data-pieza=historial-cadenas] button");
        recientes.TextContent.Trim().Should().Be("Volver a los cambios más recientes");
        recientes.Click();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2)
            .And.OnlyContain(q => q.AntesDeVersion == null);
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task La_seleccion_obsoleta_impide_que_la_paginacion_reactive_la_edicion()
    {
        var cut = ConCadenas(ConCambios(101));
        var anteriores = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Ver cambios anteriores", StringComparison.Ordinal)).Instance.OnClick;
        _cambiar = _ => Result.Fallo(Error.Crear("Contexto.SeleccionObsoleta", "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();
        await cut.InvokeAsync(() => anteriores.InvokeAsync());

        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Vuelve a cargar la página").And.NotContain("Detalle interno");
        cut.FindAll("[data-pieza=cadenas] button, [data-pieza=cadenas] select, [data-pieza=historial-cadenas] button").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("ConfiguracionInbound.Invalida")]
    [InlineData("Autorizacion.Desconocida")]
    public void Un_cambio_rechazado_muestra_el_aviso_localizado_y_recarga_sin_reintentar(string codigo)
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        _cambiar = _ => Result.Fallo(Error.Crear(codigo, "Detalle interno"));

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody tr").TextContent.Should().Contain("No se pudo guardar el modo").And.NotContain("Detalle interno");
        cut.Find("[data-pieza=cadenas] button").HasAttribute("disabled").Should().BeFalse();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
        _mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task El_doble_clic_con_el_comando_pendiente_solo_envia_un_comando()
    {
        var pausa = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorPorFuncion(p => p is CambiarInterruptorCadenaInboundCommand
            ? pausa.Task : _leer((ObtenerConfiguracionInboundQuery)p));
        Services.AddSingleton<ISender>(mediador);
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa);
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal)).Instance.OnClick;

        // Los dos eventos ya estaban en cola antes de deshabilitar el botón. Aún no ha empezado la recarga.
        await cut.InvokeAsync(async () =>
        {
            var primero = guardar.InvokeAsync();
            var segundo = guardar.InvokeAsync();
            try
            {
                mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
                mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().ContainSingle();
            }
            finally
            {
                pausa.SetResult(Result.Exito());
            }
            await Task.WhenAll(primero, segundo);
        });
        mediador.Enviadas.OfType<ObtenerConfiguracionInboundQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task El_doble_clic_con_la_recarga_en_curso_solo_envia_un_comando()
    {
        var cut = ConCadenas(ConfiguracionInboundTenant.PorOmision());
        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa);
        var guardar = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Guardar modo", StringComparison.Ordinal)).Instance.OnClick;
        var pausa = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permiso.Respuesta = pausa.Task;

        var primero = cut.InvokeAsync(() => guardar.InvokeAsync());
        var segundo = cut.InvokeAsync(() => guardar.InvokeAsync());
        try
        {
            await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=cadenas] select").HasAttribute("disabled").Should().BeTrue());
        }
        finally
        {
            pausa.SetResult(true);
        }
        await Task.WhenAll(primero, segundo);

        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void Si_se_pierde_la_respuesta_tras_guardar_se_consulta_el_resultado_sin_repetir_el_cambio()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _cambiar = cambio =>
        {
            configuracion.CambiarModo(cambio.Cadena, cambio.Modo, Autor, Instante);
            throw new TimeoutException();
        };

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] tbody td:nth-child(2)").TextContent.Should().Contain("Activa").And.Contain("No se recibió la respuesta");
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle();
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Si_falla_la_recarga_tras_guardar_se_bloquea_la_edicion_hasta_recuperar_la_version()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var cut = ConCadenas(configuracion);
        _leer = _ => throw new TimeoutException();

        ElegirModo(cut, CadenaInbound.DocumentoCaducado, ModoCadena.Activa).Click();

        cut.Find("[data-pieza=cadenas] [role=alert]").TextContent.Should().Contain("No se pudo comprobar el modo actual");
        cut.FindAll("[data-pieza=cadenas] button").Should().HaveCount(10).And.OnlyContain(b => b.HasAttribute("disabled"));
        _leer = _ => Lectura(configuracion);
        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.Find("[data-pieza=cadenas] button").HasAttribute("disabled").Should().BeFalse();
        cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain("Versión 1.");
        _mediador.Enviadas.OfType<CambiarInterruptorCadenaInboundCommand>().Should().ContainSingle();
    }

    [Fact]
    public void Sin_permiso_o_sin_linea_vigente_la_consulta_nula_no_revela_datos()
    {
        var cut = Render<GobiernoDeInbound>();

        cut.Find(".contenedor-pagina").TextContent.Should().Contain("Reglas de validación")
            .And.Contain("Estos ajustes no están disponibles para tu cuenta en esta organización.");
        _mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<ObtenerConfiguracionInboundQuery>();
        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas], [role=switch]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Gobierno de Inbound").And.NotContain("gobierno de Inbound");
    }

    private static ConfiguracionInboundTenant ConCambios(int cantidad)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        for (var i = 0; i < cantidad; i++)
            configuracion.CambiarModo(CadenaInbound.CierreDelDia, i % 2 == 0 ? ModoCadena.Activa : ModoCadena.Apagada, Autor, Instante);
        return configuracion;
    }

    [Fact]
    public void Con_exactamente_cien_cambios_no_se_ofrecen_cambios_anteriores()
    {
        _leer = _ => Lectura(ConCambios(100));

        var cut = Render<GobiernoDeInbound>();

        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(100);
        cut.FindAll("[data-pieza=historial-cadenas] button").Should().BeEmpty();
    }

    [Fact]
    public void Al_recorrer_el_historial_solo_se_piden_lecturas_con_la_version_excluida()
    {
        var configuracion = ConCambios(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial + 1);
        _leer = q => Lectura(configuracion, q.AntesDeVersion);

        var cut = Render<GobiernoDeInbound>();

        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial);
        cut.Find("[data-pieza=historial-cadenas] button").Click();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().ContainSingle().Which.Children[0].TextContent.Should().Be("1");
        cut.Find("[data-pieza=historial-cadenas] button").Click();
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(ObtenerConfiguracionInboundQuery.MaximoCambiosHistorial);
        _mediador.Enviadas.Cast<ObtenerConfiguracionInboundQuery>().Select(q => q.AntesDeVersion).Should().Equal(new int?[] { null, 2, null });
        _gobierno.Guardadas.Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_la_paginacion_se_conservan_las_cadenas_y_se_puede_volver_a_los_cambios_recientes()
    {
        var configuracion = ConCambios(101);
        _leer = q => q.AntesDeVersion is null ? Lectura(configuracion) : throw new InvalidOperationException();
        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.FindAll("[data-pieza=historial-cadenas] tbody tr").Should().HaveCount(100);
        cut.Find("[data-pieza=historial-cadenas] [role=alert]").TextContent.Should().Contain("No se pudo actualizar el historial.");
        cut.FindAll("[data-pieza=historial-cadenas] button").Single(b => b.TextContent.Trim() == "Volver a los cambios más recientes").Click();

        cut.FindAll("[data-pieza=historial-cadenas] [role=alert]").Should().BeEmpty();
        cut.Find("[data-pieza=historial-cadenas] button").TextContent.Trim().Should().Be("Ver cambios anteriores");
        _mediador.Enviadas.Cast<ObtenerConfiguracionInboundQuery>().Select(q => q.AntesDeVersion).Should().Equal(new int?[] { null, 2, null });
    }

    [Fact]
    public void Si_la_consulta_devuelve_null_al_paginar_se_retiran_los_datos_anteriores()
    {
        _leer = q => q.AntesDeVersion is null ? Lectura(ConCambios(101)) : null;
        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=historial-cadenas] button").Click();

        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas]").Should().BeEmpty();
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("Estos ajustes no están disponibles para tu cuenta en esta organización.");
    }

    [Fact]
    public void El_error_de_lectura_de_cadenas_permite_reintentar_sin_confundirse_con_la_convalidacion()
    {
        _leer = _ => throw new InvalidOperationException();
        var cut = Render<GobiernoDeInbound>();
        cut.Find(".contenedor-pagina").TextContent.Should().Contain("No se pudieron cargar las automatizaciones")
            .And.Contain("La convalidación entre organizaciones aún no está disponible.");

        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(10);
        cut.Markup.Should().NotContain("No se pudieron cargar las automatizaciones");
        _mediador.Enviadas.Should().HaveCount(2).And.OnlyContain(p => p is ObtenerConfiguracionInboundQuery);
    }

    [Theory]
    [InlineData("es-ES", "Cambiar modo", "aún no está disponible", "Termina la jornada", "Apagada", "Solo proponer", "no quita los bloqueos de acceso ni las revocaciones")]
    [InlineData("ca-ES", "Canvia el mode", "encara no està disponible", "Acaba la jornada", "Desactivada", "Només proposar", "no elimina els bloquejos d’accés ni les revocacions")]
    public void Todas_las_cadenas_y_modos_tienen_rotulo_en_la_tabla_y_el_historial(
        string cultura, string accion, string pendiente, string cierre, string apagada, string proponer, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var configuracion = ConfiguracionInboundTenant.PorOmision();
            foreach (var modo in Enum.GetValues<ModoCadena>())
                configuracion.CambiarModo(CadenaInbound.CierreDelDia, modo, Autor, Instante);
            foreach (var modo in Enum.GetValues<ModoAltaPorCif>())
                configuracion.CambiarAltaPorCif(modo, Autor, Instante);
            _leer = _ => Lectura(configuracion);

            var cut = Render<GobiernoDeInbound>();

            cut.FindAll("[data-pieza=cadenas] tbody tr").Should().HaveCount(Enum.GetValues<CadenaInbound>().Length);
            foreach (var fila in cut.FindAll("[data-pieza=cadenas] tbody tr"))
                fila.QuerySelector("button")!.GetAttribute("aria-label").Should().Be($"{accion} de «{fila.Children[0].TextContent.Trim()}»");
            cut.Find("[data-pieza=cadenas]").TextContent.Should().Contain(accion).And.Contain(pendiente).And.Contain(aviso)
                .And.NotContain("Sin información").And.NotContain("Sense informació");
            cut.Find("[data-pieza=historial-cadenas]").TextContent.Should().Contain(cierre).And.Contain(apagada).And.Contain(proponer)
                .And.NotContain("Sin información").And.NotContain("Sense informació");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_gobierno_pinta_las_secciones_y_guarda_solo_si_hay_cambios()
    {
        _gobierno.Datos = GobiernoEjemplo();
        var cut = GobiernoConGuardado();

        foreach (var rotulo in new[] { "Convalidación entre organizaciones", "Con qué organizaciones", "Qué tipos de requisito", "Condición fija", "Validado por convalidación",
                     "Validación automática por tipo de documento", "Próximamente", "Quién gestiona", "Gestiones CAE Ebro S.L.", "Permiso para gestionar", "Registro de cambios",
                     "Sin cambios por guardar." })
            cut.Markup.Should().Contain(rotulo);
        // D2: la pantalla habla en llano; ni el modelo interno (Asignación de Operación, Operador CAE, Gestor CAE) ni el producto (Inbound).
        foreach (var jerga in new[] { "Asignación de Operación", "Operador CAE", "Gestor CAE", "Gestores CAE", "Inbound" })
            cut.Find(".contenedor-pagina").TextContent.Should().NotContain(jerga);
        var auto = cut.Find("[data-pieza=validacion-automatica] [role=switch]");
        auto.HasAttribute("disabled").Should().BeTrue("la validación automática llega en la ola siguiente");
        cut.Find("[data-pieza=registro]").TextContent.Should().Contain("02/11/2026 11:05").And.Contain("Elena Gracia Sanz");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").HasAttribute("disabled").Should().BeTrue();

        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").First(c => c.ParentElement!.TextContent.Contains("Plásticos Jalón")).Change(true);

        cut.Markup.Should().Contain("Hay cambios sin guardar.");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();
        await cut.WaitForAssertionAsync(() => _gobierno.Guardadas.Should().ContainSingle());
        _gobierno.Guardadas.Single().Tenants.Should().BeEquivalentTo([TenantConservas, TenantPlasticos]);
        _gobierno.Guardadas.Single().Tipos.Should().BeEquivalentTo(["trabajador/aptitud"]);
    }

    [Fact]
    public void El_gobierno_se_niega_a_si_mismo_con_un_encargo_no_pleno()
    {
        _leer = _ => Lectura(ConfiguracionInboundTenant.PorOmision());
        _gobierno.Datos = GobiernoEjemplo();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, Roles.Administrador), new Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1")], "prueba"));
        Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>(_ => new EstadoDePrueba(principal));

        var cut = Render<GobiernoDeInbound>();

        cut.Markup.Should().Contain("no están disponibles con el encargo de administración");
        _mediador.Enviadas.Should().BeEmpty();
        cut.FindAll("[data-pieza=cadenas], [data-pieza=historial-cadenas]").Should().BeEmpty();
        cut.FindAll("[role=switch]").Should().BeEmpty();
    }

    [Fact]
    public void Con_la_convalidacion_apagada_sus_opciones_quedan_deshabilitadas()
    {
        _gobierno.Datos = GobiernoEjemplo(activa: false);

        var cut = GobiernoConGuardado();

        cut.Find("[data-pieza=convalidacion] [role=switch]").GetAttribute("aria-checked").Should().Be("false");
        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Should().OnlyContain(c => c.HasAttribute("disabled"));
    }

    // ---------------------------------------------------------------- Alineación con Outbound: cabecera, barra de filtros y marco de lista

    [Fact]
    public void Las_reglas_de_aviso_usan_la_cabecera_sin_antetitulo()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        cut.Find("h1").TextContent.Should().Contain("Reglas de aviso");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
    }

    [Fact]
    public void El_gobierno_usa_la_cabecera_sin_antetitulo_y_el_marco_de_lista_de_diseño_y_sus_interruptores_siguen_siendo_switch()
    {
        _gobierno.Datos = GobiernoEjemplo();

        var cut = Render<GobiernoDeInbound>();

        cut.Find("h1").TextContent.Should().Contain("Reglas de validación").And.NotContain("Inbound");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty();
        cut.Find(".contenedor-pagina").ClassList.Should().Contain("lista-design");
        var interruptores = cut.FindAll("[role=switch]");
        interruptores.Should().HaveCountGreaterThan(1);
        interruptores.Should().OnlyContain(s => s.HasAttribute("aria-checked"), "PastillaInterruptor es una pastilla con aria-pressed y no sustituye a un switch de ajuste");
        cut.FindAll("[aria-pressed][role=switch]").Should().BeEmpty();
    }


    // ---------------------------------------------------------------- Revisión del revisor-puente: propiedades que faltaban

    [Fact]
    public void Un_rechazo_del_servidor_no_se_confunde_con_la_pantalla_sin_backend()
    {
        _reglas.Rechazo = "Sin permiso sobre las reglas";
        _gobierno.Rechazo = "Sin permiso sobre el gobierno";

        Render<ReglasAvisoInbound>().Markup.Should().Contain("No se pudieron cargar las reglas").And.Contain("Sin permiso sobre las reglas").And.NotContain("no están disponibles");
        Render<GobiernoDeInbound>().Markup.Should().Contain("No se pudieron cargar las reglas de validación").And.Contain("Sin permiso sobre el gobierno").And.NotContain("no está disponible");
    }

    [Fact]
    public async Task Eliminar_una_regla_propia_pide_confirmacion_y_no_borra_hasta_confirmar()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = ReglasConGuardado();
        var propia = _reglas.Datos.Reglas.First(r => !r.DeSerie);

        cut.Find($"button[aria-label='Eliminar la regla {propia.Nombre}']").Click();

        _reglas.Eliminadas.Should().BeEmpty("un clic no elimina: antes hay que confirmar");
        cut.Markup.Should().Contain("Se eliminará la regla").And.Contain("No se puede deshacer");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar").Click();
        await cut.WaitForAssertionAsync(() => _reglas.Eliminadas.Should().ContainSingle().Which.Should().Be(propia.Id));
    }

    [Fact]
    public void Activar_la_convalidacion_sin_ninguna_organizacion_o_tipo_no_se_puede_guardar_y_una_busqueda_sin_resultados_lo_dice()
    {
        var vacio = GobiernoEjemplo(activa: false) with { Convalidacion = new ConvalidacionConfigurada(false, [], []) };
        _gobierno.Datos = vacio;
        var cut = GobiernoConGuardado();

        cut.Find("[data-pieza=convalidacion] [role=switch]").Click();

        cut.Markup.Should().Contain("Hay cambios sin guardar.");
        var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Contain("elige al menos una organización y un tipo");

        cut.Find("input[type=search]").Input("zzz");
        cut.Find("[data-pieza=sin-tipos]").TextContent.Should().Contain("Ningún tipo coincide con la búsqueda");
    }

    [Fact]
    public void Gobierno_no_se_ofrece_en_el_menu_a_un_Administrador_por_encargo_no_pleno()
    {
        var porEncargo = new ContextoMenuLateral(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, Roles.Administrador),
                 new Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1")], "prueba")),
            null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: true);

        var config = CatalogoMenuLateral.Visibles(porEncargo).Single(g => g.Grupo.Id == "inbound-config");

        config.Enlaces.Select(e => e.Ruta).Should().Contain("inbound/reglas-aviso").And.NotContain("inbound/gobierno");
    }

    [Fact]
    public void Se_registra_la_lectura_real_de_cadenas_se_conservan_los_servicios_pendientes_y_la_pestana_del_contrato_monta_el_panel()
    {
        var servicios = new ServiceCollection();
        servicios.AddLocalization();
        servicios.AddLogging();
        servicios.AddSingleton<ISender>(_mediador);
        servicios.AddSingleton<IAutorizacionInbound>(_permiso);
        servicios.AddScoped<PuertaAccesoDatos>();
        CaeManager.Web.Features.Inbound.InboundServicios.Registrar(servicios);
        using var proveedor = servicios.BuildServiceProvider();

        proveedor.GetRequiredService<IServicioReglasAviso>().Should().BeOfType<ServicioReglasAvisoSinBackend>();
        proveedor.GetRequiredService<IServicioGobiernoInbound>().Should().BeOfType<ServicioGobiernoInboundSinBackend>();
        proveedor.GetRequiredService<IConfiguracionCadenasInbound>().Should().BeOfType<ConfiguracionCadenasInboundConBackend>();

        // La pestaña «Requerimientos» del detalle del contrato monta el panel: lo fija el marcado, y no un test que renderice el panel suelto.
        var detalle = File.ReadAllText(Path.Combine(RaizDelRepositorio(), "src/CaeManager.Web/Features/Inbound/ContratosAcceso/Pages/ContratoAccesoDetalle.razor"));
        detalle.Should().Contain("<PanelRequerimientosContrato @key=\"claves.De(contrato.Id)\" ContratoId=\"@contrato.Id\" FechaFin=\"@contrato.FechaFin\"");
    }

    private static string RaizDelRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CaeManager.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }


    [Fact]
    public async Task Un_rechazo_al_escribir_se_dice_dentro_y_no_se_da_por_guardado()
    {
        // Reglas de aviso: guardar y pausar
        _reglas.Datos = ReglasEjemplo();
        _reglas.RechazoAlEscribir = "Sin permiso para escribir";
        var reglas = ReglasConGuardado();
        reglas.FindAll("button").Single(b => b.TextContent.Trim() == "Añadir").Click();
        Escribir(reglas, "[role=dialog] input[type=text]", "Aviso a 20 días");
        Guardar(reglas).Click();
        await reglas.WaitForAssertionAsync(() => reglas.Markup.Should().Contain("Sin permiso para escribir"));
        reglas.Markup.Should().Contain("Añadir regla de aviso", "el panel sigue abierto");

        // Gobierno
        _gobierno.Datos = GobiernoEjemplo();
        _gobierno.RechazoAlGuardar = "Sin permiso sobre el gobierno";
        var gobierno = GobiernoConGuardado();
        gobierno.FindAll("[data-pieza=convalidacion] input[type=checkbox]").First(c => c.ParentElement!.TextContent.Contains("Plásticos Jalón")).Change(true);
        gobierno.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar").Click();
        await gobierno.WaitForAssertionAsync(() => gobierno.Markup.Should().Contain("Sin permiso sobre el gobierno"));
        gobierno.Markup.Should().Contain("Hay cambios sin guardar.", "no se da por guardado");
        gobierno.FindAll("[role=switch]").Should().NotBeEmpty("la pantalla sigue con sus datos");
    }

    [Fact]
    public void Dos_tipos_con_el_mismo_nombre_en_entidades_distintas_se_marcan_por_separado()
    {
        _gobierno.Datos = GobiernoEjemplo();
        var cut = GobiernoConGuardado();

        var seguros = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Where(c => c.ParentElement!.TextContent.Trim() == "Seguro").ToList();
        seguros.Should().HaveCount(2);
        seguros[0].Change(true);

        cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]").Where(c => c.ParentElement!.TextContent.Trim() == "Seguro")
            .Count(c => c.HasAttribute("checked")).Should().Be(1);
    }

    [Fact]
    public void La_regla_que_se_envia_solo_lleva_los_campos_de_su_disparador()
    {
        var borrador = BorradorRegla.Nuevo();
        borrador.Nombre = "Aviso";
        borrador.Estados = ["Rechazado"];
        borrador.Dias = 30;

        var regla = borrador.APublica();

        regla.Estados.Should().BeEmpty("es una regla de Vencimiento");
        regla.DiasUmbral.Should().Be(30);

        borrador.Disparador = DisparadorAviso.DocumentoNuevo;
        var doc = borrador.APublica();
        doc.DiasUmbral.Should().Be(0);
        doc.RepetirCadaDias.Should().Be(0);
        doc.Estados.Should().BeEmpty();
    }

    [Fact]
    public void El_enlace_de_Reglas_de_aviso_coincide_con_los_roles_de_su_pagina()
    {
        var roles = typeof(ReglasAvisoInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Roles!.Split(',');

        foreach (var rol in new[] { Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae, Roles.Consulta })
        {
            var visible = CatalogoMenuLateral.Visibles(ContextoMenu(true, rol)).SelectMany(g => g.Enlaces).Any(e => e.Ruta == "inbound/reglas-aviso");
            visible.Should().Be(roles.Contains(rol), $"el menú y el [Authorize] de Reglas de aviso deben coincidir para {rol}");
        }
    }

    // ---------------------------------------------------------------- Menú y autorización

    private static ContextoMenuLateral ContextoMenu(bool lineaInbound, string rol) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
        null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: lineaInbound);

    [Fact]
    public void La_configuracion_de_Inbound_solo_aparece_con_la_linea_vigente_y_Gobierno_solo_al_Administrador()
    {
        CatalogoMenuLateral.Visibles(ContextoMenu(false, Roles.Administrador)).Select(g => g.Grupo.Id).Should().NotContain("inbound-config");

        var admin = CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.Administrador)).Single(g => g.Grupo.Id == "inbound-config");
        admin.Grupo.Titulo.Should().Be("Configuración");
        admin.Enlaces.Select(e => e.Ruta).Should().Contain(["inbound/reglas-aviso", "inbound/gobierno"]);

        var gestor = CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.GestorCae)).Single(g => g.Grupo.Id == "inbound-config");
        gestor.Enlaces.Select(e => e.Ruta).Should().Contain("inbound/reglas-aviso").And.NotContain("inbound/gobierno");

        CatalogoMenuLateral.Visibles(ContextoMenu(true, Roles.Consulta)).Select(g => g.Grupo.Id).Should().NotContain("inbound-config");
    }

    [Fact]
    public void Gobierno_exige_el_rol_Administrador_y_Reglas_de_aviso_no_admite_Consulta()
    {
        var gobierno = typeof(GobiernoDeInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single();
        gobierno.Roles.Should().Be(Roles.Administrador);

        var reglas = typeof(ReglasAvisoInbound).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single();
        reglas.Roles!.Split(',').Should().NotContain(Roles.Consulta);
    }

    // ---------------------------------------------------------------- Vista previa: sin backend, las pantallas no fingen guardar

    private const string AvisoVista = "Vista previa: esta pantalla aún no guarda los cambios.";

    // Los flujos de guardado se prueban con la vista previa apagada (así será la pantalla cuando entre su backend); lo que ve hoy quien
    // entra, con la vista previa encendida, lo fijan los tests de esta sección.
    private IRenderedComponent<ReglasAvisoInbound> ReglasConGuardado() => Render<ReglasAvisoInbound>(p => p.Add(c => c.VistaPrevia, false));

    private IRenderedComponent<GobiernoDeInbound> GobiernoConGuardado() => Render<GobiernoDeInbound>(p => p.Add(c => c.VistaPrevia, false));

    private IReadOnlyList<ToastMensaje> Avisos => Services.GetRequiredService<ToastService>().Mensajes;

    [Fact]
    public void Las_reglas_de_aviso_marcan_la_vista_previa_conservan_la_lectura_y_no_dejan_escribir()
    {
        _reglas.Datos = ReglasEjemplo();

        var cut = Render<ReglasAvisoInbound>();

        cut.Find("[data-pieza=aviso-vista-previa]").TextContent.Should().Be(AvisoVista);
        cut.Find("[data-pieza=banda]").GetAttribute("role").Should().Be("status");
        // Lo que tenía la pantalla sigue: cabecera, notas, filtros, filas, De serie y cada regla se puede abrir para leerla.
        cut.Find("h1").TextContent.Should().Contain("Reglas de aviso");
        cut.Find("[data-pieza=nota-firma]").TextContent.Should().Contain("vía TALVEG");
        cut.FindAll("input[placeholder='Filtrar: regla, Centro o destinatario']").Should().ContainSingle();
        cut.FindAll("tbody tr").Should().HaveCount(4);
        cut.Markup.Should().Contain("De serie");
        var editar = cut.FindAll("button").Where(b => b.TextContent.Trim() == "Editar").ToList();
        editar.Should().HaveCount(4).And.OnlyContain(b => !b.HasAttribute("disabled"));
        // Lo que fingiría guardar queda deshabilitado, con el motivo.
        List<AngleSharp.Dom.IElement> Deshabilitadas() => cut.FindAll("button").Where(b => b.TextContent.Trim() is "Añadir" or "Eliminar").Concat(cut.FindAll("[role=switch]")).ToList();
        Deshabilitadas().Should().HaveCount(1 + 2 + 4).And.OnlyContain(b => b.HasAttribute("disabled") && b.GetAttribute("title") == AvisoVista);

        // Aunque quien usa el navegador les quite el `disabled` (en Blazor Server se puede), el clic no llega al servicio ni dice «guardado».
        // bUnit no despacha eventos a un elemento deshabilitado: sin quitar el atributo este bloque pasaría por vacío. Tras cada clic la
        // página se repinta y los manejadores cambian de identidad, así que cada elemento se vuelve a buscar.
        for (var i = 0; i < 7; i++)
        {
            var b = Deshabilitadas()[i];
            b.RemoveAttribute("disabled");
            b.Click();
        }
        _reglas.Cambios.Should().BeEmpty();
        _reglas.Eliminadas.Should().BeEmpty();
        Avisos.Should().BeEmpty();
        cut.Markup.Should().NotContain("Se eliminará la regla").And.NotContain("Añadir regla de aviso");
    }

    [Theory]
    [InlineData("es-ES", "(sin asunto)", "(sin cuerpo)")]
    [InlineData("ca-ES", "(sense assumpte)", "(sense cos)")]
    public void La_vista_previa_localiza_el_asunto_y_el_cuerpo_vacios(string cultura, string asunto, string cuerpo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var regla = Regla("Aviso") with { Asunto = "", Cuerpo = " " };
            _reglas.Datos = ReglasEjemplo() with { Reglas = [regla] };
            var cut = Render<ReglasAvisoInbound>();

            cut.Find("[aria-label='Editar la regla Aviso']").Click();

            cut.Find(".ra-correo-a").TextContent.Should().Be(asunto);
            cut.Find(".ra-correo-t").TextContent.Should().Be(cuerpo);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void El_editor_de_una_regla_en_vista_previa_se_lee_pero_no_se_guarda()
    {
        _reglas.Datos = ReglasEjemplo();
        var cut = Render<ReglasAvisoInbound>();

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Editar").Click();

        cut.Find("[role=dialog] [data-pieza=aviso-vista-previa]").TextContent.Should().Be(AvisoVista);
        cut.Markup.Should().Contain("Editar regla de aviso").And.Contain("Vista previa con datos ficticios");
        var guardar = Guardar(cut);
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(AvisoVista);
        // CWE-602: el disabled es del cliente y puede quitarse; con el atributo fuera, el clic tampoco debe llegar al servicio.
        guardar.RemoveAttribute("disabled");
        guardar.Click();
        _reglas.Guardadas.Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public void El_gobierno_marca_la_vista_previa_conserva_la_lectura_y_no_deja_guardar()
    {
        _gobierno.Datos = GobiernoEjemplo();

        var cut = Render<GobiernoDeInbound>();

        cut.Find("[data-pieza=aviso-vista-previa]").TextContent.Should().Be(AvisoVista);
        cut.Find("[data-pieza=banda]").GetAttribute("role").Should().Be("status");
        foreach (var rotulo in new[] { "Convalidación entre organizaciones", "Con qué organizaciones", "Qué tipos de requisito", "Condición fija",
                     "Validación automática por tipo de documento", "Próximamente", "Quién gestiona", "Permiso para gestionar", "Registro de cambios", "Sin cambios por guardar." })
            cut.Markup.Should().Contain(rotulo);
        cut.Find("[data-pieza=registro]").TextContent.Should().Contain("Elena Gracia Sanz");
        cut.Find("input[type=search]").HasAttribute("disabled").Should().BeFalse("buscar un tipo es leer, no guardar");

        var interruptor = cut.Find("[data-pieza=convalidacion] [role=switch]");
        interruptor.HasAttribute("disabled").Should().BeTrue();
        interruptor.GetAttribute("title").Should().Be(AvisoVista);
        var opciones = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]");
        opciones.Should().NotBeEmpty().And.OnlyContain(c => c.HasAttribute("disabled"));
        var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(AvisoVista);

        // Aunque se quite el `disabled` en el navegador, el servidor no anota el cambio ni guarda (bUnit no despacha a un elemento deshabilitado).
        // Tras cada acción la página se repinta y los manejadores cambian de identidad: cada elemento se vuelve a buscar.
        var interruptorLibre = cut.Find("[data-pieza=convalidacion] [role=switch]");
        interruptorLibre.RemoveAttribute("disabled");
        interruptorLibre.Click();
        var opcionLibre = cut.FindAll("[data-pieza=convalidacion] input[type=checkbox]")[0];
        opcionLibre.RemoveAttribute("disabled");
        opcionLibre.Change(true);
        var guardarLibre = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar");
        guardarLibre.RemoveAttribute("disabled");
        guardarLibre.Click();
        cut.Markup.Should().NotContain("Hay cambios sin guardar.").And.NotContain("Guardado.");
        _gobierno.Guardadas.Should().BeEmpty();
        Avisos.Should().BeEmpty();
    }

    [Fact]
    public void Con_la_vista_previa_apagada_ni_las_reglas_ni_el_gobierno_pintan_el_aviso()
    {
        _reglas.Datos = ReglasEjemplo();
        _gobierno.Datos = GobiernoEjemplo();

        ReglasConGuardado().FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
        GobiernoConGuardado().FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Falsos

    private sealed class EstadoDePrueba(ClaimsPrincipal principal) : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
    {
        public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(principal));
    }

    private sealed class ReglasFalso : IServicioReglasAviso
    {
        public ReglasDeAviso? Datos { get; set; }

        public string? Rechazo { get; set; }

        public List<Guid> Eliminadas { get; } = [];

        public List<ReglaAviso> Guardadas { get; } = [];

        public List<(Guid Id, bool Activa)> Cambios { get; } = [];

        public Task<RespuestaConfiguracion<ReglasDeAviso>> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Rechazo is not null ? RespuestaConfiguracion<ReglasDeAviso>.Rechazada(Rechazo)
                : Datos is null ? RespuestaConfiguracion<ReglasDeAviso>.NoDisponible : RespuestaConfiguracion<ReglasDeAviso>.Correcta(Datos));

        public string? RechazoAlEscribir { get; set; }

        public List<ReglaAviso> Creadas { get; } = [];

        public Task<RespuestaConfiguracion<ReglaAviso>> CrearAsync(ReglaAviso regla, CancellationToken cancellationToken = default)
        {
            Creadas.Add(regla);
            return Guardar(regla);
        }

        public Task<RespuestaConfiguracion<ReglaAviso>> EditarAsync(ReglaAviso regla, CancellationToken cancellationToken = default) => Guardar(regla);

        private Task<RespuestaConfiguracion<ReglaAviso>> Guardar(ReglaAviso regla)
        {
            Guardadas.Add(regla);
            return Task.FromResult(RechazoAlEscribir is not null ? RespuestaConfiguracion<ReglaAviso>.Rechazada(RechazoAlEscribir) : RespuestaConfiguracion<ReglaAviso>.Correcta(regla));
        }

        public Task<RespuestaConfiguracion<ReglaAviso>> CambiarEstadoAsync(Guid id, bool activa, CancellationToken cancellationToken = default)
        {
            Cambios.Add((id, activa));
            if (RechazoAlEscribir is not null) return Task.FromResult(RespuestaConfiguracion<ReglaAviso>.Rechazada(RechazoAlEscribir));
            return Task.FromResult(RespuestaConfiguracion<ReglaAviso>.Correcta(Datos!.Reglas.First(r => r.Id == id) with { Activa = activa }));
        }

        public Task<RespuestaConfiguracion<Guid>> EliminarAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Eliminadas.Add(id);
            return Task.FromResult(RespuestaConfiguracion<Guid>.Correcta(id));
        }
    }

    private sealed class GobiernoFalso : IServicioGobiernoInbound
    {
        public GobiernoInbound? Datos { get; set; }

        public string? Rechazo { get; set; }

        public List<ConvalidacionConfigurada> Guardadas { get; } = [];

        public Task<RespuestaConfiguracion<GobiernoInbound>> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Rechazo is not null ? RespuestaConfiguracion<GobiernoInbound>.Rechazada(Rechazo)
                : Datos is null ? RespuestaConfiguracion<GobiernoInbound>.NoDisponible : RespuestaConfiguracion<GobiernoInbound>.Correcta(Datos));

        public string? RechazoAlGuardar { get; set; }

        public Task<RespuestaConfiguracion<GobiernoInbound>> GuardarConvalidacionAsync(ConvalidacionConfigurada configuracion, CancellationToken cancellationToken = default)
        {
            Guardadas.Add(configuracion);
            if (RechazoAlGuardar is not null) return Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.Rechazada(RechazoAlGuardar));
            Datos = Datos! with { Convalidacion = configuracion };
            return Task.FromResult(RespuestaConfiguracion<GobiernoInbound>.Correcta(Datos));
        }
    }
}
