using System.Globalization;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Components;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas de validación del Tenant TCE sobre el backend de la demo mínima (DECISION_LOG 2026-11-17, opción b):
/// <see cref="ServicioValidacionInboundConBackend"/> con un mediador falso. Fija lo que cambia de comportamiento al
/// cablearlas: la cola pinta los pendientes reales, los certificados de solo conclusión solo admiten Validar y
/// para los demás documentos Validar, Rechazar y Marcar documento incompleto mandan <see cref="RegistrarVeredictoInboundCommand"/>
/// (Rechazar, con su causa y su motivo), el motivo sigue siendo obligatorio, el veredicto previo ofrece Deshacer durante 10 s y el
/// documento resuelto deja la cola. Datos ficticios.
/// </summary>
public partial class ValidacionInboundConBackendTests : BunitContext
{
    private static readonly Guid Contrato = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid DocA = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid DocB = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid TipoTce = Guid.Parse("00000000-0000-0000-0000-0000000000f1");

    private static readonly Guid Usuario = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private readonly RelojConPlazos _reloj = new();
    private readonly MediadorFalso _mediador;
    private readonly AperturasValidacionInbound _aperturas = new();

    private sealed class DisponibilidadFalsa : IDisponibilidadDevolucionCertificado
    {
        public bool Abierta { get; set; } = true;
        public Exception? Fallo { get; set; }

        public Task<bool> EstaAbiertaAsync(CancellationToken cancellationToken) =>
            Fallo is { } fallo ? Task.FromException<bool>(fallo) : Task.FromResult(Abierta);
    }

    private readonly DisponibilidadFalsa _devoluciones = new();

    private sealed class UsuarioFijo : CaeManager.Application.Common.ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.Empty);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public CaeManager.Application.Common.PapelActivo Papel { get; set; } = CaeManager.Application.Common.PapelActivo.TenantDeOrigen;
        public Exception? FalloAlLeerElPapel { get; set; }
        public Task<CaeManager.Application.Common.PapelActivo> ObtenerPapelActivoAsync() =>
            FalloAlLeerElPapel is { } fallo ? Task.FromException<CaeManager.Application.Common.PapelActivo>(fallo) : Task.FromResult(Papel);
        public string? HuellaSello { get; set; } = new('a', 64);
        public Task<string?> ObtenerHuellaSelloDeLaSesionAsync() => Task.FromResult(HuellaSello);
    }
    private readonly UsuarioFijo _usuarioFijo = new();
    private readonly OpcionesValidacionInbound _opciones = new() { Habilitado = true };

    public ValidacionInboundConBackendTests()
    {
        _mediador = new(_reloj);
        Services.AddSingleton<TimeProvider>(_reloj);
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<ISender>(_mediador);
        Services.AddSingleton(Options.Create(_opciones));
        Services.AddSingleton<IDisponibilidadDevolucionCertificado>(_devoluciones);
        Services.AddScoped<IServicioValidacionInbound, ServicioValidacionInboundConBackend>();
        Services.AddSingleton(_aperturas);
        Services.AddSingleton<CaeManager.Application.Common.ICurrentUserService>(_usuarioFijo);
        Services.AddScoped<ColaEnCursoValidacion>();
        Services.AddScoped<FilasPorValidarEnPantalla>();
        Services.AddScoped<IPersonaEnCentroPorValidar, PersonaEnCentroFalsa>();
        Services.AddSingleton<CaeManager.Application.Common.ITenantActual>(new TenantEfectivoDePrueba(Guid.NewGuid()));
        Services.AddScoped<ContextWorkspaceService>();
        _mediador.Cola.AddRange([Pendiente(DocA, "Ana Pérez"), Pendiente(DocB, "Luis Gil")]);
    }

    [Fact]
    public void La_opcion_de_Validar_viene_apagada_por_defecto() =>
        new OpcionesValidacionInbound().Habilitado.Should().BeFalse();

    /// <summary>
    /// Solo la clave enciende la validación, en cualquier entorno (DECISION_LOG 2026-11-17, 2757bac y cc7e68e). El entorno
    /// se da por las dos vías por las que el host real lo expone, el contenedor (<see cref="IHostEnvironment"/>) y la clave
    /// <c>environment</c> de la configuración, para que una guarda que vuelva a leerlo por cualquiera de ellas haga fallar
    /// las filas de Production y Staging. Que Program.cs no lo filtre lo fija ValidacionInboundRegistradaEnProgramTests.
    /// </summary>
    [Theory]
    [InlineData("Production", "true", true)]
    [InlineData("Staging", "true", true)]
    [InlineData("Development", "true", true)]
    [InlineData("Production", "false", false)]
    [InlineData("Staging", "false", false)]
    [InlineData("Development", "false", false)]
    [InlineData("Production", null, false)]
    [InlineData("Staging", null, false)]
    [InlineData("Development", null, false)]
    public void La_opcion_la_enciende_solo_su_clave_en_cualquier_entorno(string entorno, string? valor, bool esperado)
    {
        var configuracion = new ConfigurationBuilder()
            .AddInMemoryCollection(valor is null
                ? [new(HostDefaults.EnvironmentKey, entorno)]
                : [new(HostDefaults.EnvironmentKey, entorno), new("Inbound:Validacion:Habilitado", valor)])
            .Build();
        var servicios = new ServiceCollection();
        servicios.AddSingleton<ISender>(_mediador);
        servicios.AddSingleton<IHostEnvironment>(new EntornoFalso(entorno));

        servicios.AddValidacionInbound(configuracion);

        servicios.BuildServiceProvider().GetRequiredService<IOptions<OpcionesValidacionInbound>>().Value.Habilitado
            .Should().Be(esperado);
    }

    [Fact]
    public async Task Incompleto_exige_una_opcion_y_una_explicacion_que_quepan_juntas_y_no_se_cuela_por_Rechazar()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var id = Fila(DocA);
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        var documento = _mediador.Cola.First();

        var solicitud = new SolicitudMarcarIncompleto(id, "Falta una página", "La segunda.", documento.FechaEmision, documento.FechaVencimiento, huella);
        var sinElegir = await servicio.MarcarIncompletoAsync(solicitud with { Falta = string.Empty });
        var opcion = await servicio.MarcarIncompletoAsync(solicitud with { Falta = "No existe" });
        var vacia = await servicio.MarcarIncompletoAsync(solicitud with { Explicacion = "  " });
        var maximo = ServicioValidacionInboundConBackend.LongitudMaximaExplicacion - "Falta una página. ".Length;
        var larga = await servicio.MarcarIncompletoAsync(solicitud with { Explicacion = new string('a', maximo + 1) });
        var rechazo = await servicio.RechazarAsync(new SolicitudRechazar(id, "Incompleto", "Falta la segunda.",
            documento.FechaEmision, documento.FechaVencimiento, huella));

        sinElegir.Mensaje.Should().Be("Elige qué falta en la lista.");
        opcion.Mensaje.Should().Be("Elige qué falta en la lista.");
        vacia.Mensaje.Should().Be("Explica qué tiene que completar la Empresa contratista.");
        larga.Mensaje.Should().Be($"La explicación no puede superar {maximo} caracteres.");
        rechazo.Mensaje.Should().Be("Elige un motivo de la lista.");
        _mediador.Comandos.Should().BeEmpty();

        var justo = await servicio.MarcarIncompletoAsync(solicitud with { Explicacion = new string('a', maximo) });
        justo.Valor!.Veredicto.Should().Be(VeredictoValidacion.Incompleto);
        justo.Valor.Deshacible.Should().BeTrue();
    }

    /// <summary>De esos dos identificadores depende la cola de una persona en un Centro.</summary>
    [Fact]
    public async Task Cada_fila_de_la_cola_lleva_su_contrato_y_su_Trabajador()
    {
        _mediador.Cola.Clear();
        var otroContrato = Guid.NewGuid();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez"));
        _mediador.Cola.Add(Pendiente(DocB, "Montajes Moncayo S.L.") with { ContratoAccesoId = otroContrato, TrabajadorId = null });

        var cola = await Services.GetRequiredService<IServicioValidacionInbound>().ObtenerColaAsync();

        cola.Valor!.Documentos.Select(d => (d.ContratoAccesoId, d.TrabajadorId)).Should().BeEquivalentTo(
            [((Guid?)Contrato, _mediador.Cola[0].TrabajadorId), (otroContrato, null)]);
    }

    [Fact]
    public async Task Incompleto_guarda_la_opcion_en_catalan_y_Deshacer_devuelve_el_documento_a_la_cola()
    {
        var culturaPrevia = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
            await servicio.ObtenerColaAsync();
            var huella = await EntregarAsync(servicio, DocA);
            var fila = _mediador.Cola[0];
            var alta = await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(
                Fila(DocA), "Falta un anexo", "El segon.", fila.FechaEmision, fila.FechaVencimiento, huella));

            _mediador.Comandos.Should().ContainSingle().Which.Rechazo!.Motivo.Should().Be("Falta un annex. El segon.");
            (await servicio.ObtenerColaAsync()).Valor!.Documentos.Should().ContainSingle();
            var deshecho = await servicio.DeshacerAsync(alta.Valor!.VeredictoId);
            deshecho.Valor!.Veredicto.Should().Be(VeredictoValidacion.Incompleto);
            (await servicio.ObtenerColaAsync()).Valor!.Documentos.Should().HaveCount(2);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culturaPrevia;
        }
    }

    [Fact]
    public async Task Con_la_opcion_apagada_no_se_lee_nada_ni_se_registran_veredictos()
    {
        _opciones.Habilitado = false;
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var id = ServicioValidacionInboundConBackend.IdDeFila(Contrato, DocA);

        var cola = await servicio.ObtenerColaAsync();
        var documento = await servicio.ObtenerDocumentoAsync(id);
        var validar = await servicio.ValidarAsync(new SolicitudValidar(id, null, null, ConfirmadoConErrores: true, []));
        var rechazar = await servicio.RechazarAsync(new SolicitudRechazar(id, "Otro", "Falta la firma.", null, null));
        var incompleto = await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(id, "Otro", "Falta la firma.", null, null));

        cola.Should().Be(RespuestaValidacion<ColaValidacion>.NoDisponible);
        documento.Should().Be(RespuestaValidacion<DocumentoAValidar>.NoDisponible);
        validar.Should().Be(RespuestaValidacion<VeredictoRegistrado>.NoDisponible);
        rechazar.Should().Be(RespuestaValidacion<VeredictoRegistrado>.NoDisponible);
        incompleto.Should().Be(RespuestaValidacion<VeredictoRegistrado>.NoDisponible);
        _mediador.Consultas.Should().Be(0, "apagada, la lectura Inbound no deja trazas en los Tenants de las Empresas contratistas");
        _mediador.Comandos.Should().BeEmpty();
        Render<DocumentosPorValidar>().Markup.Should().Contain("La cola de validación no está disponible");
    }

    private sealed class EntornoFalso(string nombre) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = nombre;
        public string ApplicationName { get; set; } = "CaeManager.Web";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static DocumentoPendienteInboundDto Pendiente(Guid documento, string titular, Guid? tipo = null) =>
        new(Contrato, documento, "Formación PRL", tipo ?? TipoTce, Guid.NewGuid(), titular, "12345678Z", "Montajes Moncayo S.L.",
            "B12345674", "Planta Zaragoza Norte", new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
            EstadoVigenciaDocumento.VenceEnFecha, SoloConclusionAptitud: false, SubidoPorQuienValida: false,
            SubidoUtc: new DateTime(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc));

    private static Guid Fila(Guid documento) => ServicioValidacionInboundConBackend.IdDeFila(Contrato, documento);

    // Un certificado no se pide al abrir la ficha; los demás los pide el visor, y aquí se dan por entregados salvo que se diga.
    private IRenderedComponent<ValidacionDocumento> Detalle(Guid documento, bool entregado = true)
    {
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, Fila(documento)));
        if (entregado && _mediador.Cola.Any(d => d.DocumentoOrigenId == documento && !d.SoloConclusionAptitud)) SimularVisualizacion(cut, [1], documento);
        // «Al terminar, pasar al siguiente» viene marcada: se desmarca para ver el estado del documento tras el veredicto.
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        return cut;
    }

    // La ficha con su archivo ya entregado y la lectura confirmada por la persona.
    private IRenderedComponent<ValidacionDocumento> Abrir(Guid fila, IRenderedComponent<ValidacionDocumento>? cut = null)
    {
        if (cut is null) cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, fila));
        else cut.Render(p => p.Add(x => x.Id, fila));
        if (_mediador.Cola.FirstOrDefault(d => Fila(d.DocumentoOrigenId) == fila) is { SoloConclusionAptitud: false } abierto)
            SimularVisualizacion(cut, [1], abierto.DocumentoOrigenId);
        return cut;
    }

    // Lo mismo sin pantalla: entrega el archivo a la apertura del servicio y devuelve su huella.
    private async Task<string> EntregarAsync(IServicioValidacionInbound servicio, Guid documento)
    {
        var enlace = (await servicio.ObtenerDocumentoAsync(Fila(documento))).Valor!.UrlDescarga;
        var apertura = Guid.Parse(enlace[(enlace.IndexOf('=') + 1)..]);
        VerEnPantalla(apertura, documento, [1]);
        return HuellaDe([1]);
    }

    // Click(), Change() e Input() no esperan si otro hilo aún no ha soltado la pantalla: tras un await pasa a veces, la acción queda
    // en cola y lo siguiente se comprueba antes de tiempo. Aquí se espera a que se haga y se pinte, no a que termine el manejador:
    // se puede usar con una respuesta retenida.
    private static void EnPantalla(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> cut, Action accion) =>
        cut.InvokeAsync(accion).GetAwaiter().GetResult();

    private static void Pulsar(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        EnPantalla(cut, () => cut.FindAll("button").First(b => (b.GetAttribute("aria-label") ?? b.TextContent.Trim()) == texto).Click());

    // Elegir un motivo y recuperar el borrador tras un conflicto ceden el paso antes de llevar el foco: hay que esperar al manejador.
    private static Task PulsarYEsperar(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        cut.FindAll("button").First(b => (b.GetAttribute("aria-label") ?? b.TextContent.Trim()) == texto).ClickAsync(new());

    // El botón lleva el texto del idioma en curso.
    private static void PulsarValidar(IRenderedComponent<ValidacionDocumento> cut) =>
        Pulsar(cut, CultureInfo.CurrentUICulture.Name == "ca-ES" ? "Validar document" : "Validar documento");

    private static void ElegirConclusion(IRenderedComponent<ValidacionDocumento> cut, string conclusion) =>
        EnPantalla(cut, () => cut.Find($"#vd-conclusion input[value={conclusion}]").Change(conclusion));

    // El motivo de rechazo son opciones a la vista; lo que falta, un desplegable.
    private static Task Elegir(IRenderedComponent<ValidacionDocumento> cut, string opcion) =>
        cut.FindAll($"[data-motivo='{opcion}']") is [var motivo] ? motivo.ClickAsync(new()) : cut.Find("select").ChangeAsync(new() { Value = opcion });

    private static string? Elegido(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.FindAll("[data-motivo][aria-pressed=true]") is [var motivo]
            ? motivo.GetAttribute("data-motivo")
            : cut.Find("select option[selected]").GetAttribute("value");

    private static void EnIdioma(string cultura, Action comprobar)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            comprobar();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private void Confirmar(IRenderedComponent<ValidacionDocumento> cut) =>
        EnPantalla(cut, () => cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).Click());

    private static Task ConfirmarYEsperar(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());

    private Guid[] PrepararEmpate(int cantidad)
    {
        _mediador.Cola.Clear();
        for (var i = 0; i < cantidad; i++)
            _mediador.Cola.Add(Pendiente(Guid.NewGuid(), $"Persona {i}"));
        return _mediador.Cola.Select(d => Fila(d.DocumentoOrigenId)).Order().ToArray();
    }

    [Theory]
    [InlineData("es-ES", "El historial de versiones todavía no está disponible.")]
    [InlineData("ca-ES", "L'historial de versions encara no està disponible.")]
    public void El_historial_que_no_se_ha_leido_no_se_presenta_como_vacio(string idioma, string aviso)
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez") with { NuevaVersionEnRevision = true });
        _mediador.Cola.Add(Pendiente(DocB, "Luis Gil"));

        EnIdioma(idioma, () =>
        {
            foreach (var documento in new[] { DocA, DocB })
            {
                var historial = Detalle(documento).Find(".vd-historial");
                historial.QuerySelector("summary")!.TextContent.Trim().Should().Be("Historial", "sin lectura no hay recuento");
                historial.QuerySelector("p")!.TextContent.Trim().Should().Be(aviso);
            }
        });
    }

    [Theory]
    [InlineData("es-ES", "Se descartó tu validación anterior sin aplicarla. Vuelve a revisar el documento.")]
    [InlineData("ca-ES", "Es va descartar la teva validació anterior sense aplicar-la. Torna a revisar el document.")]
    public void La_cola_y_la_ficha_avisan_del_descarte_solo_en_el_documento_afectado(string idioma, string aviso)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { ValidacionDescartada = true };
        EnIdioma(idioma, () =>
        {
            var cola = Render<DocumentosPorValidar>();
            cola.Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().Contain(aviso);
            cola.Find($"tr[data-documento='{Fila(DocB)}']").TextContent.Should().NotContain(aviso);
            Detalle(DocA).Find(".vd-lateral").TextContent.Should().Contain(aviso);
            Detalle(DocB).Find(".vd-lateral").TextContent.Should().NotContain(aviso);
        });
    }

    [Theory]
    [InlineData("es-ES", "Hay otra más reciente por validar")]
    [InlineData("ca-ES", "N'hi ha una de més recent per validar")]
    public void La_cola_y_la_ficha_avisan_solo_en_la_subida_anterior_sin_ocultar_ninguna(string idioma, string aviso)
    {
        var anterior = _mediador.Cola[0];
        _mediador.Cola[1] = anterior with { DocumentoOrigenId = DocB, SubidoUtc = anterior.SubidoUtc.AddMinutes(1) };
        EnIdioma(idioma, () =>
        {
            var cola = Render<DocumentosPorValidar>();
            cola.Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().Contain(aviso);
            cola.Find($"tr[data-documento='{Fila(DocB)}']").TextContent.Should().NotContain(aviso);
            Detalle(DocA).Find(".vd-nota-version").TextContent.Should().Be(aviso);
            Detalle(DocB).FindAll(".vd-nota-version").Should().BeEmpty();
        });
    }

    [Fact]
    public void No_se_comparan_certificados_empates_ni_filas_de_otro_trabajador_contrato_o_requisito()
    {
        var anterior = _mediador.Cola[0];
        var posterior = anterior with { SubidoUtc = anterior.SubidoUtc.AddMinutes(1) };
        _mediador.Cola[1] = posterior with { DocumentoOrigenId = DocB, SoloConclusionAptitud = true };
        _mediador.Cola.Add(anterior with { DocumentoOrigenId = Guid.NewGuid() });
        _mediador.Cola.Add(posterior with { DocumentoOrigenId = Guid.NewGuid(), TrabajadorId = Guid.NewGuid() });
        _mediador.Cola.Add(posterior with { DocumentoOrigenId = Guid.NewGuid(), ContratoAccesoId = Guid.NewGuid() });
        _mediador.Cola.Add(posterior with { DocumentoOrigenId = Guid.NewGuid(), TipoDocumentoId = Guid.NewGuid() });
        _mediador.Cola.Add(anterior with { DocumentoOrigenId = Guid.NewGuid(), SoloConclusionAptitud = true, SubidoUtc = anterior.SubidoUtc.AddMinutes(-1) });

        var cola = Render<DocumentosPorValidar>();
        cola.FindAll("tr[data-documento]").Should().HaveCount(_mediador.Cola.Count);
        cola.FindAll(".dpv-documento [role=note]").Should().BeEmpty();
        Detalle(DocA).FindAll(".vd-nota-version").Should().BeEmpty();
        Detalle(DocB).FindAll(".vd-nota-version").Should().BeEmpty();
    }

    [Fact]
    public void La_cola_y_el_documento_senalan_solo_la_nueva_version_de_uno_ya_validado()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez") with { NuevaVersionEnRevision = true });
        _mediador.Cola.Add(Pendiente(DocB, "Luis Gil"));

        EnIdioma("es-ES", () =>
        {
            var cola = Render<DocumentosPorValidar>();
            cola.Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().Contain("Nueva versión");
            cola.Find($"tr[data-documento='{Fila(DocB)}']").TextContent.Should().NotContain("Nueva versión");

            var nota = Detalle(DocA).Find(".vd-nota-version").TextContent;
            nota.Should().Contain("El documento anterior se validó. Eso no garantiza que siga vigente.");
            Detalle(DocB).FindAll(".vd-nota-version").Should().BeEmpty();
        });
        EnIdioma("ca-ES", () =>
        {
            Render<DocumentosPorValidar>().Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().Contain("Nova versió");
            Detalle(DocA).Find(".vd-nota-version").TextContent.Should().Contain("Nova versió")
                .And.Contain("El document anterior es va validar. Això no garanteix que continuï vigent.");
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_paginar_el_selector_la_ficha_actualiza_la_marca_y_decide_con_el_borrador_y_las_fechas_vistas(bool marcadaAlAbrir)
    {
        var id = PrepararEmpate(21)[0];
        void Marcar(bool marcada)
        {
            var i = _mediador.Cola.FindIndex(d => Fila(d.DocumentoOrigenId) == id);
            _mediador.Cola[i] = _mediador.Cola[i] with { NuevaVersionEnRevision = marcada };
        }
        // Fechas propias: con las de las demás filas no se sabría de cuál salen las del comando.
        var abierto = _mediador.Cola.FindIndex(d => Fila(d.DocumentoOrigenId) == id);
        var visto = _mediador.Cola[abierto] = _mediador.Cola[abierto] with { FechaEmision = new(2026, 2, 14), FechaVencimiento = new(2028, 2, 14) };
        Marcar(marcadaAlAbrir);
        var cut = Abrir(id);
        cut.FindAll(".vd-nota-version").Should().HaveCount(marcadaAlAbrir ? 1 : 0);
        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        EnPantalla(cut, () => cut.Find("textarea").Input("Falta el sello."));
        EnPantalla(cut, () => cut.Find(".vd-pendientes-boton").Click());

        Marcar(!marcadaAlAbrir);
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        await cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));

        _mediador.Consultas.Should().Be(2, "control: el selector ha vuelto a leer la cola");
        cut.FindAll(".vd-nota-version").Should().HaveCount(marcadaAlAbrir ? 0 : 1);
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta el sello.");

        await PulsarYEsperar(cut, "Rechazar documento");
        var comando = _mediador.Comandos.Should().ContainSingle().Which;
        (comando.ContratoAccesoId, comando.DocumentoOrigenId).Should().Be((visto.ContratoAccesoId, visto.DocumentoOrigenId));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(visto.FechaEmision, visto.FechaVencimiento));
        comando.Rechazo.Should().Be(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.FaltaFirmaOSello, "Falta el sello."));
    }

    [Fact]
    public async Task Al_rechazar_la_nueva_version_sin_avanzar_se_retira_el_aviso_y_Deshacer_lo_repone()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez") with { NuevaVersionEnRevision = true });
        var cut = Detalle(DocA);
        cut.FindAll(".vd-nota-version").Should().ContainSingle();

        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        EnPantalla(cut, () => cut.Find("textarea").Input("Falta el sello."));
        await PulsarYEsperar(cut, "Rechazar documento");

        _mediador.Comandos.Should().ContainSingle();
        cut.Markup.Should().Contain("Ana Pérez", "control: la ficha sigue abierta");
        cut.FindAll(".vd-nota-version").Should().BeEmpty();

        await cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Deshacer", StringComparison.Ordinal)).ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.FindAll(".vd-nota-version").Should().ContainSingle());
    }

    private const string EstadoPagina = ".paginador[role=group][aria-label='Páginas de documentos por validar'] [role=status]";

    [Fact]
    public async Task Al_paginar_se_mantienen_el_buscador_la_tabla_y_el_paginador_hasta_que_llegan_las_filas()
    {
        PrepararEmpate(21);
        var cut = Render<DocumentosPorValidar>();
        var barra = cut.FindComponent<BarraFiltros>().Instance;
        var campo = cut.FindComponent<CampoTexto>().Instance;
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        var espera = _mediador.RetenerLectura();

        var cambio = cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));
        await cut.WaitForAssertionAsync(() => cut.Find(".dpv").GetAttribute("aria-busy").Should().Be("true"));
        cut.FindComponent<BarraFiltros>().Instance.Should().BeSameAs(barra);
        cut.FindComponent<CampoTexto>().Instance.Should().BeSameAs(campo);
        cut.FindComponent<PaginadorSimple>().Instance.Should().BeSameAs(paginador);
        cut.FindAll(".dpv-tabla tr[data-documento]").Should().HaveCount(20);
        cut.Find(EstadoPagina).TextContent.Should().Be("Página 1 de 2");

        espera.SetResult();
        await cambio;
        cut.Find(".dpv").GetAttribute("aria-busy").Should().Be("false");
        cut.Find(EstadoPagina).TextContent.Should().Be("Página 2 de 2");
        _mediador.Consultas.Should().Be(2);
    }

    [Fact]
    public async Task Al_reintentar_tras_fallar_la_paginacion_no_se_pintan_el_contador_ni_el_subtitulo_hasta_recuperar_la_cola()
    {
        PrepararEmpate(21);
        var cut = Render<DocumentosPorValidar>();
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("21");
        cut.FindAll(".dpv-subtitulo").Should().ContainSingle();

        _mediador.RetenerLectura().SetException(new InvalidOperationException());
        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));
        cut.Markup.Should().Contain("No se pudo cargar la cola");

        var espera = _mediador.RetenerLectura();
        var reintento = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new());
        await _mediador.InicioLectura;
        try
        {
            await cut.WaitForAssertionAsync(() => cut.FindComponents<EstadoCargando>().Should().ContainSingle());
            cut.FindAll(".cabecera-listado-contador").Should().BeEmpty();
            cut.FindAll(".dpv-subtitulo").Should().BeEmpty();
        }
        finally
        {
            espera.TrySetResult();
            await reintento;
        }

        cut.Find(EstadoPagina).TextContent.Should().Be("Página 2 de 2");
        cut.Find(".cabecera-listado-contador").TextContent.Should().Be("21");
        cut.FindAll(".dpv-subtitulo").Should().ContainSingle();
    }

    [Fact]
    public async Task Filtrar_agrupar_y_buscar_reutilizan_la_lectura_incluso_al_quitar_el_filtro()
    {
        PrepararEmpate(23);
        var cut = Render<DocumentosPorValidar>();
        var barra = cut.FindComponent<BarraFiltros>().Instance;
        _mediador.Cola.Clear();

        await cut.Find("input[data-filtro-pantalla]").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Persona 22" });
        cut.FindComponent<BarraFiltros>().Instance.Should().BeSameAs(barra);
        cut.FindAll("tr[data-documento]").Should().ContainSingle().Which.TextContent.Should().Contain("Persona 22");
        EnPantalla(cut, () => cut.Find("[data-keytip-nombre='Agrupar']").Click());
        EnPantalla(cut, () => cut.FindAll("[role=menuitemradio]").Single(b => b.TextContent.Trim() == "Sin agrupar").Click());
        var franja = cut.FindComponent<FranjaEstado>().Instance;
        var tramoSinFilas = franja.Recuentos!.First(par => par.Value == 0).Key;
        await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync(tramoSinFilas));
        cut.FindAll("tr[data-documento]").Should().BeEmpty();
        await cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync(null));
        await cut.InvokeAsync(() => barra.BusquedaChanged.InvokeAsync(""));
        cut.FindComponent<PaginadorSimple>().Instance.TotalElementos.Should().Be(23);
        _mediador.Orden.Should().Equal("Materializar", "Cola");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_lectura_en_vuelo_conserva_la_fila_al_validar_o_rechazar(bool validar)
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        var fila = _mediador.Cola.First();
        var espera = _mediador.RetenerLectura();
        var lectura = servicio.ObtenerColaAsync(new(DocumentoAbierto: Fila(DocA)));

        var veredicto = validar
            ? servicio.ValidarAsync(new(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) })
            : servicio.RechazarAsync(new(Fila(DocA), "Otro", "Falta la firma.", fila.FechaEmision, fila.FechaVencimiento, huella));
        espera.SetResult();
        await lectura;
        (await veredicto).Aceptada.Should().BeTrue();
        _mediador.Comandos.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(DocA);
        if (validar)
            _mediador.Comandos.Single().IdentidadVista!.CoincideCon(fila.Identificador).Should().BeTrue();
    }

    [Fact]
    public async Task No_se_infiere_el_numero_visto_de_la_cola_si_falta_en_la_solicitud()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        var fila = _mediador.Cola.First();
        var resultado = await servicio.ValidarAsync(new(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento,
            true, [], HuellaVista: huella));

        resultado.EsConflicto.Should().BeTrue();
        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Refrescar_la_cola_no_sustituye_la_identidad_que_se_mostro_en_el_visor()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var abierto = (await servicio.ObtenerDocumentoAsync(Fila(DocA))).Valor!;
        var huella = await EntregarAsync(servicio, DocA);
        _mediador.Cola[0] = _mediador.Cola[0] with { Identificador = "X1234567L" };
        await servicio.ObtenerColaAsync(new(DocumentoAbierto: abierto.Id));

        var resultado = await servicio.ValidarAsync(new(abierto.Id, abierto.Emision, abierto.Vencimiento,
            true, [], HuellaVista: huella)
        { IdentidadVista = abierto.IdentidadVista });

        resultado.EsConflicto.Should().BeTrue();
        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Deshacer_espera_a_que_termine_la_lectura_de_la_cola_en_curso()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var veredicto = Guid.NewGuid();
        var espera = _mediador.RetenerLectura();
        var lectura = servicio.ObtenerColaAsync();
        await _mediador.InicioLectura;

        var deshacer = servicio.DeshacerAsync(veredicto);
        try
        {
            _mediador.Deshechos.Should().BeEmpty();
            deshacer.IsCompleted.Should().BeFalse();
        }
        finally
        {
            espera.TrySetResult();
        }
        await lectura;
        (await deshacer.WaitAsync(TimeSpan.FromSeconds(5))).Aceptada.Should().BeTrue();
        _mediador.Deshechos.Should().ContainSingle().Which.VeredictoId.Should().Be(veredicto);
    }

    [Fact]
    public async Task Una_lectura_superada_y_la_salida_de_la_cola_cancelan_las_consultas()
    {
        PrepararEmpate(43);
        var cut = Render<DocumentosPorValidar>();
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        _mediador.RetenerLectura();
        var segunda = cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));
        var anterior = await _mediador.InicioLectura;
        _mediador.RetenerLectura();
        var tercera = cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(3));
        var actual = await _mediador.InicioLectura;
        anterior.IsCancellationRequested.Should().BeTrue();
        await DisposeComponentsAsync();
        actual.IsCancellationRequested.Should().BeTrue();
        await Task.WhenAll(segunda, tercera);
    }

    [Fact]
    public async Task Al_salir_del_documento_se_cancela_la_lectura_del_selector()
    {
        var ids = PrepararEmpate(21);
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[0]));
        cut.Find(".vd-pendientes-boton").Click();
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        _mediador.RetenerLectura();
        var cambio = cut.InvokeAsync(() => paginador.PaginaActualChanged.InvokeAsync(2));
        var token = await _mediador.InicioLectura;
        await DisposeComponentsAsync();
        token.IsCancellationRequested.Should().BeTrue();
        await cambio;
    }

    [Fact]
    public async Task Las_paginas_desempatan_por_fila_y_releen_la_cola_aunque_cambie_el_orden_de_entrada()
    {
        var ids = PrepararEmpate(43);
        var cut = Render<DocumentosPorValidar>();
        var vistos = new List<Guid>();
        for (var numero = 1; numero <= 3; numero++)
        {
            if (numero > 1)
            {
                _mediador.Cola.Reverse();
                await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(numero));
            }
            var paginador = cut.FindComponent<PaginadorSimple>().Instance;
            paginador.PaginaActual.Should().Be(numero);
            paginador.TotalElementos.Should().Be(43);
            paginador.TotalPaginas.Should().Be(3);
            var filas = cut.FindAll("tr[data-documento]");
            filas.Should().HaveCount(numero == 3 ? 3 : 20);
            vistos.AddRange(filas.Select(f => Guid.Parse(f.GetAttribute("data-documento")!)));
        }
        vistos.Should().Equal(ids);
        _mediador.Consultas.Should().Be(3);
        EnPantalla(cut, () => cut.Find(".dpv-grupo button").Click());
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().Equal(ids);
    }

    [Fact]
    public async Task Al_cambiar_de_pagina_una_revocacion_vacia_la_cola_y_descarta_las_filas_anteriores()
    {
        var ids = PrepararEmpate(21);
        var cut = Render<DocumentosPorValidar>();
        cut.FindAll("tr[data-documento]").Should().HaveCount(20);
        _mediador.Cola.Clear();
        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));

        _mediador.Consultas.Should().Be(2);
        cut.FindAll("tr[data-documento]").Should().BeEmpty();
        cut.Markup.Should().Contain("No te queda nada por validar");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        (await servicio.ObtenerDocumentoAsync(ids[0])).Valor.Should().BeNull();
    }

    [Fact]
    public void Siguiente_desde_la_ultima_fila_salta_a_la_pagina_siguiente_sin_decidir()
    {
        var ids = PrepararEmpate(23);
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[19]));

        var siguiente = _mediador.Cola.Single(d => Fila(d.DocumentoOrigenId) == ids[20]);
        cut.Find(".vd-siguiente").GetAttribute("title").Should().Be($"{siguiente.Titular} · {siguiente.TipoDocumentoNombre}");
        Pulsar(cut, "Siguiente (J)");

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(ids[20].ToString());
        _mediador.Comandos.Should().BeEmpty();
        _mediador.Consultas.Should().Be(1);
    }

    [Fact]
    public async Task El_enlace_directo_y_el_avance_tras_decidir_cruzan_la_pagina_y_la_ultima_se_reajusta()
    {
        var ids = PrepararEmpate(21);
        var cut = Abrir(ids[19]);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(ids[20].ToString());
        Abrir(ids[20], cut);
        _mediador.Consultas.Should().Be(2, "solo la ficha de destino relee la cola tras el veredicto");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var pagina = (await servicio.ObtenerColaAsync(new(Numero: 2))).Valor!;
        pagina.Numero.Should().Be(1);
        pagina.Documentos.Should().HaveCount(20);
        pagina.Documentos.Last().Id.Should().Be(ids[20]);
        pagina.Ids.Should().NotContain(ids[19]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Si_desaparece_el_destino_automatico_se_vuelve_al_principio_o_se_termina_el_recorrido(bool quedaPendiente, bool colaVacia)
    {
        var ids = PrepararEmpate(25);
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([ids[24], ids[0], ids[1]]);
        var cut = Abrir(ids[0]);
        var navegacion = Services.GetRequiredService<BunitNavigationManager>();
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        navegacion.Uri.Should().EndWith(ids[1].ToString());

        _mediador.Cola.RemoveAll(d => colaVacia || Fila(d.DocumentoOrigenId) == ids[1] ||
            (!quedaPendiente && Fila(d.DocumentoOrigenId) == ids[24]));
        Abrir(ids[1], cut);

        if (quedaPendiente)
        {
            navegacion.Uri.Should().EndWith(ids[24].ToString());
            navegacion.History.First().Options.ReplaceHistoryEntry.Should().BeTrue();
            cut.FindComponents<EstadoCargando>().Should().ContainSingle();
            cut.Markup.Should().NotContain("El documento no está disponible");
            Abrir(ids[24], cut);
            cut.Find(".vd-pendientes-boton").Click();
            cut.Find(".vd-fila-actual a").GetAttribute("href").Should().EndWith(ids[24].ToString());
            cut.Find(EstadoPagina).TextContent.Should().Be("Página 2 de 2");
        }
        else
        {
            navegacion.Uri.Should().EndWith(ids[1].ToString());
            if (colaVacia)
                cut.Markup.Should().Contain("No te queda nada por validar");
            else
                cut.Markup.Should().Contain("Has terminado este recorrido.").And.Contain("Quedan 22 documentos por validar en la cola.")
                    .And.NotContain("No te queda nada por validar");
            cut.Find("a[href='/inbound/validacion']").TextContent.Should().Contain("Volver a Documentos por validar");
        }
        _mediador.Consultas.Should().Be(2);
    }

    [Fact]
    public void Al_validar_el_ultimo_del_recorrido_se_indica_si_queda_un_documento_en_la_cola()
    {
        var ids = PrepararEmpate(2);
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([ids[0]]);
        var cut = Abrir(ids[0]);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        cut.Markup.Should().Contain("Has terminado este recorrido.").And.Contain("Queda 1 documento por validar en la cola.")
            .And.NotContain("No te queda nada por validar");
        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty();
    }

    [Fact]
    public void Al_terminar_el_recorrido_se_cuenta_toda_la_cola_aunque_el_selector_tenga_una_busqueda()
    {
        PrepararEmpate(3);
        var id = Fila(_mediador.Cola[0].DocumentoOrigenId);
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([id]);
        var cut = Abrir(id);
        cut.Find(".vd-pendientes-boton").Click();
        cut.Find(".vd-pendientes-panel input").Input("Persona 0");
        cut.FindAll(".vd-pendientes-panel tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Persona 0");
        cut.Find(".vd-pendientes-boton").Click();
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        cut.Markup.Should().Contain("Has terminado este recorrido.").And.Contain("Quedan 2 documentos por validar en la cola.")
            .And.NotContain("No te queda nada por validar");
    }

    [Fact]
    public void Si_falla_la_relectura_tras_validar_el_unico_documento_no_se_da_la_cola_por_terminada_hasta_reintentar()
    {
        var id = PrepararEmpate(1).Single();
        var cut = Abrir(id);
        Pulsar(cut, "Validar documento");
        _mediador.RetenerLectura().SetException(new InvalidOperationException());
        Confirmar(cut);

        _mediador.Comandos.Should().ContainSingle();
        _mediador.Consultas.Should().Be(2);
        cut.Find("[role=alert][data-pieza=cola-sin-comprobar]").TextContent.Should().Contain("No se pudieron cargar los documentos pendientes.");
        cut.Markup.Should().NotContain("No te queda nada por validar").And.NotContain("Has terminado este recorrido.");

        // Mientras tanto ha entrado otro documento: el reintento lo cuenta.
        _mediador.Espera = null;
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocB, "Luis Gil"));
        Pulsar(cut, "Reintentar");

        _mediador.Comandos.Should().ContainSingle("reintentar solo relee la cola");
        cut.Markup.Should().Contain("Has terminado este recorrido.").And.Contain("Queda 1 documento por validar en la cola.")
            .And.NotContain("No se pudieron cargar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_salto_elige_el_primer_posterior_autorizado_aunque_este_en_otra_pagina(bool desapareceTambienElPosterior)
    {
        var ids = PrepararEmpate(25);
        var esperado = desapareceTambienElPosterior ? ids[3] : ids[24];
        Services.GetRequiredService<ColaEnCursoValidacion>().Fijar([ids[2], ids[0], ids[1], ids[24], ids[3]]);
        var cut = Abrir(ids[0]);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.Cola.RemoveAll(d => Fila(d.DocumentoOrigenId) == ids[1] ||
            (desapareceTambienElPosterior && Fila(d.DocumentoOrigenId) == ids[24]));
        Abrir(ids[1], cut);

        var navegacion = Services.GetRequiredService<BunitNavigationManager>();
        navegacion.Uri.Should().EndWith(esperado.ToString());
        navegacion.History.First().Options.ReplaceHistoryEntry.Should().BeTrue();
        Abrir(esperado, cut);
        cut.Find(".vd-pendientes-boton").Click();
        cut.Find(".vd-fila-actual a").GetAttribute("href").Should().EndWith(esperado.ToString());
        _mediador.Consultas.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Un_documento_ausente_abierto_a_mano_o_por_enlace_no_se_sustituye(bool aMano)
    {
        var ids = PrepararEmpate(3);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[0]));
        if (aMano) Pulsar(cut, "Siguiente (J)");
        var destino = navegacion.Uri;
        _mediador.Cola.RemoveAll(d => Fila(d.DocumentoOrigenId) == ids[1]);
        cut.Render(p => p.Add(x => x.Id, ids[1]));

        cut.Markup.Should().Contain("El documento no está disponible");
        navegacion.Uri.Should().Be(destino);
        _mediador.Consultas.Should().Be(2);
    }

    [Fact]
    public void Decidir_la_unica_fila_de_la_ultima_pagina_vuelve_a_la_primera_pendiente()
    {
        var ids = PrepararEmpate(21);
        var cut = Abrir(ids[20]);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Comandos.Should().ContainSingle();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(ids[0].ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_aviso_permite_deshacer_mientras_se_relee_la_cola_tras_el_ultimo_veredicto(bool deshacer)
    {
        var id = PrepararEmpate(1).Single();
        var cut = Abrir(id);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var origen = navegacion.Uri;
        Pulsar(cut, "Validar documento");
        var espera = _mediador.RetenerLectura();
        _mediador.RegistroAsincrono = true;
        var envio = cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());
        var lectura = await _mediador.InicioLectura;
        try
        {
            _mediador.Comandos.Should().ContainSingle();
            await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Deshacer ("));
            cut.FindComponent<DialogoConfirmacion>().Instance.Visible.Should().BeFalse();
            if (deshacer)
            {
                _mediador.Espera = null;
                await cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Deshacer", StringComparison.Ordinal)).ClickAsync(new());
                (await _mediador.LecturaCanceladaAlDeshacer).Should().BeTrue();
                lectura.IsCancellationRequested.Should().BeTrue();
                _mediador.Deshechos.Should().ContainSingle();
            }
        }
        finally
        {
            espera.TrySetResult();
            await envio;
        }

        navegacion.Uri.Should().Be(origen);
        if (deshacer)
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
        else
            cut.Markup.Should().Contain("No te queda nada por validar");
    }

    [Fact]
    public async Task Durante_Deshacer_se_mantiene_la_carga_y_si_se_rechaza_se_recupera_la_ficha_de_destino()
    {
        var ids = PrepararEmpate(2);
        var cut = Abrir(ids[0]);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.RespuestaDeshacer = Result.Fallo(VeredictoInboundErrores.PlazoPasado);
        var espera = _mediador.RetenerLectura(inclusoSiSeCancela: true);
        // Conservamos la tarea de la carga para esperar su render final aunque el aviso también se repinte.
        var destino = Microsoft.AspNetCore.Components.ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(ValidacionDocumento.Id)] = ids[1] });
        var carga = cut.InvokeAsync(() => cut.Instance.SetParametersAsync(destino));
        var lectura = await _mediador.InicioLectura;
        var cancelada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registro = lectura.Register(() => cancelada.TrySetResult());
        await cut.WaitForAssertionAsync(() => cut.FindComponents<EstadoCargando>().Should().ContainSingle());
        _mediador.Espera = null;
        var respuesta = _mediador.EsperaDeshacer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var deshacer = cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Deshacer", StringComparison.Ordinal)).ClickAsync(new());
        try
        {
            // Deshacer cancela la lectura y espera a que libere el contexto antes de enviar el comando.
            await cancelada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            espera.SetResult();
            (await _mediador.LecturaCanceladaAlDeshacer).Should().BeTrue();
            await carga.WaitAsync(TimeSpan.FromSeconds(5));
            cut.FindComponents<EstadoCargando>().Should().ContainSingle();
            cut.Markup.Should().NotContain("El documento no está disponible");
        }
        finally
        {
            espera.TrySetResult();
            respuesta.TrySetResult();
            await deshacer;
        }
        _mediador.Consultas.Should().Be(4, "la cola se vuelve a leer tras comprobar en qué quedó la decisión");
        SimularVisualizacion(cut, [1], _mediador.Cola.Single(d => Fila(d.DocumentoOrigenId) == ids[1]).DocumentoOrigenId);
        await cut.WaitForAssertionAsync(() =>
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse());
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().HaveCount(2)
            .And.StartWith(VeredictoInboundErrores.PlazoPasado.Mensaje).And.Contain(m => m.Contains("todavía no se ha aplicado"));
    }

    [Fact]
    public async Task Marcar_el_avance_durante_la_relectura_no_da_por_terminada_la_cola_con_pendientes()
    {
        var ids = PrepararEmpate(2);
        var cut = Abrir(ids[0]);
        cut.Find(".vd-pie-decision .vd-destino input").Change(false);
        Pulsar(cut, "Validar documento");
        var espera = _mediador.RetenerLectura();
        var envio = cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new());
        await _mediador.InicioLectura;
        try
        {
            EnPantalla(cut, () => cut.Find(".vd-pie-decision .vd-destino input").Change(true));
        }
        finally
        {
            espera.TrySetResult();
            await envio;
        }

        cut.Markup.Should().NotContain("No te queda nada por validar");
        EnPantalla(cut, () => cut.Find(".vd-pendientes-boton").Click());
        cut.Find(".vd-pendientes-panel tbody a").GetAttribute("href").Should().EndWith(ids[1].ToString());
    }

    [Fact]
    public void Sin_avance_automatico_el_selector_reajusta_la_ultima_pagina_al_reabrirlo()
    {
        var ids = PrepararEmpate(21);
        var cut = Abrir(ids[20]);
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.Consultas.Should().Be(2, "decidir relee la cola aunque no se avance");
        cut.Find(".vd-pendientes-boton").Click();
        _mediador.Consultas.Should().Be(2);

        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        paginador.PaginaActual.Should().Be(1);
        paginador.TotalElementos.Should().Be(20);
        cut.FindAll(".vd-pendientes-panel tbody tr").Should().HaveCount(20);
    }

    [Fact]
    public void El_selector_conserva_la_busqueda_al_reabrir_sin_releer()
    {
        var ids = PrepararEmpate(23);
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[0]));
        cut.Find(".vd-pendientes-boton").Click();
        cut.Find(".vd-pendientes-panel input").Input("Persona 22");
        cut.Find(".vd-pendientes-boton").Click();
        cut.Find(".vd-pendientes-boton").Click();

        cut.Find(".vd-pendientes-panel input").GetAttribute("value").Should().Be("Persona 22");
        cut.FindAll(".vd-pendientes-panel tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Persona 22");
        cut.FindAll(".vd-filtros-entidad button")[1].Click();
        cut.FindAll(".vd-pendientes-panel tbody tr").Should().BeEmpty();
        _mediador.Orden.Should().Equal("Materializar", "Cola");
    }

    [Fact]
    public async Task Un_fallo_del_selector_oculta_el_resumen_y_permite_reintentar_con_el_borrador_intacto()
    {
        var ids = PrepararEmpate(21);
        var cut = Abrir(ids[0]);
        var documento = cut.Find("section.vd-datos").TextContent;
        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        EnPantalla(cut, () => cut.Find("textarea").Input("Falta la firma."));
        EnPantalla(cut, () => cut.Find(".vd-pendientes-boton").Click());
        _mediador.RetenerLectura().SetException(new InvalidOperationException());
        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));

        cut.Find(".vd-pendientes-panel [role=alert]").TextContent.Should().Contain("documentos pendientes");
        cut.Find("section.vd-datos").TextContent.Should().Be(documento);
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la firma.");
        cut.Find(".vd-siguiente").GetAttribute("title").Should().Be("siguiente documento");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var fila = _mediador.Cola.Single(d => Fila(d.DocumentoOrigenId) == ids[1]);
        SimularVisualizacion(cut, [1], fila.DocumentoOrigenId);
        (await servicio.ValidarAsync(new(ids[1], fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: HuellaDe([1])) { IdentidadVista = new(fila.Identificador) })).Aceptada.Should().BeFalse();
        _mediador.Comandos.Should().BeEmpty();

        _mediador.Espera = null;
        await PulsarYEsperar(cut, "Reintentar");
        cut.Find(EstadoPagina).TextContent.Should().Be("Página 2 de 2");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la firma.");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Tras_fallar_el_selector_el_Command_decide_si_se_puede_validar_o_rechazar_la_fila_abierta(bool validar, bool acepta)
    {
        var ids = PrepararEmpate(21);
        var cut = Abrir(ids[0]);
        cut.Find(".vd-pendientes-boton").Click();
        _mediador.RetenerLectura().SetException(new InvalidOperationException());
        await cut.InvokeAsync(() => cut.FindComponent<PaginadorSimple>().Instance.PaginaActualChanged.InvokeAsync(2));

        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var fila = _mediador.Cola.Single(d => Fila(d.DocumentoOrigenId) == ids[0]);
        if (!acepta) _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
        var resultado = validar
            ? await servicio.ValidarAsync(new(ids[0], fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: HuellaDe([1])) { IdentidadVista = new(fila.Identificador) })
            : await servicio.RechazarAsync(new(ids[0], "Otro", "Falta la firma.", fila.FechaEmision, fila.FechaVencimiento, HuellaDe([1])));

        resultado.Aceptada.Should().Be(acepta);
        _mediador.Comandos.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(fila.DocumentoOrigenId);
    }

    [Fact]
    public void La_ficha_localiza_la_segunda_pagina_en_una_sola_lectura_y_el_selector_vuelve_a_la_primera()
    {
        var ids = PrepararEmpate(23);
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[21]));
        _mediador.Consultas.Should().Be(1);
        cut.Find(".vd-pendientes-boton").Click();
        var paginador = cut.FindComponent<PaginadorSimple>().Instance;
        paginador.PaginaActual.Should().Be(2);
        paginador.TotalElementos.Should().Be(23);
        cut.Find(".vd-fila-actual a").GetAttribute("href").Should().EndWith(ids[21].ToString());
        cut.Find(".vd-pendientes-panel .paginador button").Click();
        cut.FindComponent<PaginadorSimple>().Instance.PaginaActual.Should().Be(1);
        cut.FindAll(".vd-pendientes-panel tbody tr").Should().HaveCount(20);
        _mediador.Consultas.Should().Be(2);
    }

    [Fact]
    public async Task Cada_pagina_conserva_la_subida_del_original_en_la_fila_y_el_detalle()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var inicio = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);
        var originales = Enumerable.Range(0, 5).Select(i =>
            Pendiente(Guid.NewGuid(), $"Persona {i}") with { SubidoUtc = inicio.AddHours(i) }).ToArray();
        _mediador.Cola.Clear();
        _mediador.Cola.AddRange(originales);

        for (var numero = 1; numero <= 3; numero++)
        {
            _mediador.Cola.Reverse();
            var pagina = (await servicio.ObtenerColaAsync(new(Numero: numero, Tamano: 2))).Valor!;
            var esperados = originales.Skip((numero - 1) * 2).Take(2).ToArray();
            pagina.Documentos.Select(f => f.Id).Should().Equal(esperados.Select(d => Fila(d.DocumentoOrigenId)));
            pagina.Documentos.Select(f => f.SubidoUtc).Should().Equal(esperados.Select(d => d.SubidoUtc));
            foreach (var fila in pagina.Documentos)
            {
                var detalle = (await servicio.ObtenerDocumentoAsync(fila.Id)).Valor!;
                detalle.SubidoUtc.Should().Be(fila.SubidoUtc);
            }
        }
        _mediador.Consultas.Should().Be(3);
    }

    [Fact]
    public async Task La_cola_y_el_detalle_conservan_la_hora_de_subida_aunque_la_emision_invierta_el_orden()
    {
        var ahora = new DateTimeOffset(2026, 12, 13, 11, 0, 0, TimeSpan.Zero);
        var subidaA = ahora.AddHours(-1).UtcDateTime;
        var subidaB = ahora.AddHours(-13).UtcDateTime;
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaEmision = new DateOnly(2026, 11, 1), SubidoUtc = subidaA };
        _mediador.Cola[1] = _mediador.Cola[1] with { FechaEmision = new DateOnly(2026, 12, 12), SubidoUtc = subidaB };
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();

        var cola = (await servicio.ObtenerColaAsync()).Valor!;
        var filas = LogicaValidacionInbound.Ordenar(cola.Documentos);

        filas.Select(f => f.Id).Should().Equal(Fila(DocB), Fila(DocA));
        filas.Select(f => f.SubidoUtc).Should().Equal(subidaB, subidaA);
        foreach (var fila in filas)
        {
            LogicaValidacionInbound.Tramo(fila, ahora).Should().Be(TramoAntiguedad.MenosDe24h);
            var detalle = (await servicio.ObtenerDocumentoAsync(fila.Id)).Valor!;
            detalle.SubidoUtc.Should().Be(fila.SubidoUtc);
        }
    }

    [Fact]
    public async Task La_cola_y_la_ficha_usan_el_rotulo_de_Empresa_no_disponible_sin_inventar_un_CIF()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Empresa") with
        {
            TrabajadorId = null,
            Titular = null,
            Identificador = null,
            EmpresaContratista = null,
            CifEmpresaContratista = null,
        });
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();

        var fila = (await servicio.ObtenerColaAsync()).Valor!.Documentos.Single();
        var ficha = (await servicio.ObtenerDocumentoAsync(Fila(DocA))).Valor!;

        fila.Titular.Should().Be("Empresa no disponible");
        fila.EmpresaContratista.Should().Be("Empresa no disponible");
        ficha.EmpresaContratista.Should().Be("Empresa no disponible");
        ficha.DatosAVerificar.Should().ContainSingle().Which.ValorFicha.Should().Be("Empresa no disponible");
        ficha.CifEmpresaContratista.Should().Be("—");
    }

    private string CamposDeVistaRapida(IRenderedComponent<DocumentosPorValidar> cut, Guid documento)
    {
        cut.Find($"tr[data-documento='{Fila(documento)}'] .dpv-col-vista button").Click();
        var abierta = Services.GetRequiredService<ContextWorkspaceService>().FrameActual!;
        abierta.EntidadId.Should().Be(Fila(documento));
        var panel = Render<DocumentoPorValidarWorkspacePanel>(p => p
            .Add(c => c.EntidadId, abierta.EntidadId).Add(c => c.PestanaActiva, abierta.PestanaActiva));
        return string.Join(" ", panel.FindAll(".campo-info").Select(c =>
            c.QuerySelector(".campo-info-etiqueta")!.TextContent.Trim() + " " + c.QuerySelector(".campo-info-valor")!.TextContent.Trim()));
    }

    [Fact]
    public void Las_fechas_en_vista_rapida_distinguen_el_original_de_su_renovacion_con_y_sin_agrupacion_por_requerimiento()
    {
        var original = _mediador.Cola[0] with { FechaVencimiento = new DateOnly(2026, 12, 13) };
        _mediador.Cola[0] = original;
        _mediador.Cola[1] = original with
        {
            DocumentoOrigenId = DocB,
            FechaEmision = new DateOnly(2026, 12, 13),
            FechaVencimiento = new DateOnly(2027, 1, 13),
            SubidoUtc = new DateTime(2026, 12, 13, 9, 30, 0, DateTimeKind.Utc)
        };
        var cut = Render<DocumentosPorValidar>();

        cut.FindAll(".dpv-grupo").Should().ContainSingle().Which.TextContent.Should().Contain(original.TipoDocumentoNombre);
        cut.Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().NotContainAny("01/03/2026", "13/12/2026");
        cut.Find($"tr[data-documento='{Fila(DocB)}']").TextContent.Should().NotContainAny("Emisión", "Vencimiento", "13/01/2027");
        CamposDeVistaRapida(cut, DocA).Should()
            .Contain("Emisión 01/03/2026").And.Contain("Vencimiento 13/12/2026").And.NotContain("13/01/2027");
        CamposDeVistaRapida(cut, DocB).Should()
            .Contain("Emisión 13/12/2026").And.Contain("Vencimiento 13/01/2027").And.NotContain("01/03/2026");

        cut.Find("[data-keytip-nombre='Agrupar']").Click();
        cut.FindAll("[role=menuitemradio]").Single(b => b.TextContent.Trim() == "Sin agrupar").Click();
        var identidad = cut.Find($"tr[data-documento='{Fila(DocB)}'] .dpv-identidad");
        identidad.PreviousElementSibling!.TextContent.Should().Be(original.TipoDocumentoNombre);
        CamposDeVistaRapida(cut, DocB).Should().Contain("Emisión 13/12/2026").And.Contain("Vencimiento 13/01/2027");
    }

    [Theory]
    [InlineData("es-ES", "Emisión", "Vencimiento", "Sin fecha indicada")]
    [InlineData("ca-ES", "Emissió", "Venciment", "Sense data indicada")]
    public void La_vista_rapida_sin_vencimiento_lo_indica_en_el_idioma_de_la_cola(string cultura, string emision, string vencimiento, string sinFecha)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaVencimiento = null, EstadoVigencia = EstadoVigenciaDocumento.SinConfirmar };
        EnIdioma(cultura, () =>
        {
            var cut = Render<DocumentosPorValidar>();
            cut.Find($"tr[data-documento='{Fila(DocA)}']").TextContent.Should().NotContainAny(emision, vencimiento, sinFecha);
            CamposDeVistaRapida(cut, DocA).Should()
                .Contain($"{emision} 01/03/2026").And.Contain($"{vencimiento} {sinFecha}");
        });
    }

    [Fact]
    public async Task Al_filtrar_y_paginar_cada_fila_conserva_sus_fechas_en_orden_de_subida()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var primero = _mediador.Cola[0];
        var segundo = primero with
        {
            DocumentoOrigenId = DocB,
            SubidoUtc = primero.SubidoUtc.AddHours(1),
            FechaEmision = primero.FechaEmision.AddDays(-1),
            FechaVencimiento = null,
            EstadoVigencia = EstadoVigenciaDocumento.SinConfirmar
        };
        _mediador.Cola[1] = segundo;
        _mediador.Cola.Add(primero with { DocumentoOrigenId = Guid.NewGuid(), Centro = "Otro Centro" });
        var consulta = new ConsultaCola(Tamano: 1, Filtros: new FiltrosCola(Centro: primero.Centro), Agrupacion: AgrupacionCola.Requerimiento);

        foreach (var original in new[] { primero, segundo })
        {
            var pagina = (await servicio.ObtenerColaAsync(consulta)).Valor!;
            pagina.TotalPaginas.Should().Be(2);
            var fila = pagina.Documentos.Should().ContainSingle().Which;
            fila.Id.Should().Be(Fila(original.DocumentoOrigenId));
            fila.Emision.Should().Be(original.FechaEmision);
            fila.Vencimiento.Should().Be(original.FechaVencimiento);
            consulta = consulta with { Numero = consulta.Numero + 1 };
        }
    }

    [Fact]
    public void La_cola_pinta_los_pendientes_del_backend_sin_inventar_una_lectura_con_IA()
    {
        var cut = Render<DocumentosPorValidar>();

        cut.Markup.Should().Contain("Ana Pérez").And.Contain("Luis Gil").And.Contain("Montajes Moncayo S.L.").And.Contain("Planta Zaragoza Norte");
        cut.FindAll("td.col-estado").Should().NotBeEmpty().And.OnlyContain(c => c.TextContent.Trim() == "Sin lectura con IA");
        cut.FindAll("tbody input[type=checkbox]").Should().OnlyContain(c => c.HasAttribute("disabled"), "sin lectura con IA nada entra en lote");
    }

    [Fact]
    public void El_documento_se_abre_con_Validar_habilitado_con_descarga_del_original_y_sin_Deshacer_que_no_existe()
    {
        var cut = Detalle(DocA);

        cut.Find("section.vd-datos").TextContent.Should().Contain("Ana Pérez").And.Contain("12345678Z").And.NotContain("No detectado",
            "sin lectura con IA se ve de quién es el documento por la ficha, sin inventar lo que pone el documento");
        cut.FindAll(".vd-dato-ficha").Should().HaveCount(2);
        cut.FindAll(".vd-aviso-lectura").Should().ContainSingle();
        cut.FindAll(".vd-dato-aviso, .vd-propuesta").Should().BeEmpty();
        cut.Markup.Should().NotContain("Revisa el documento y comprueba los datos.").And.NotContain("Propuesta de la IA");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();

        // Demo P6: «Descargar documento» lleva al endpoint Inbound del par (contrato, Documento original) de la fila, no al de Outbound.
        var descargar = cut.Find("a.vd-descargar");
        descargar.GetAttribute("href").Should().StartWith($"/inbound/validacion/contratos/{Contrato}/documentos/{DocA}/archivo?apertura=");
        descargar.HasAttribute("download").Should().BeTrue();
        descargar.TextContent.Should().Be("Descargar documento");
        cut.Markup.Should().NotContain("El documento todavía no se puede mostrar ni descargar aquí.");
    }

    /// <summary>
    /// Cada petición del visor es una apertura registrada en el Tenant propietario: decidir no puede repetirla, y otro documento
    /// es otro visor.
    /// </summary>
    [Fact]
    public async Task El_visor_ensena_la_misma_descarga_no_se_recarga_mientras_se_decide_y_cambia_con_el_documento()
    {
        var cut = Detalle(DocA);
        var visor = cut.FindComponent<VisorDocumentoValidacion>().Instance;
        var direccion = Direccion(cut);
        direccion.Should().StartWith(cut.Find("a.vd-descargar").GetAttribute("href") + "&visor=");
        cut.Find("iframe").GetAttribute("title").Should().NotContainAny("Ana Pérez", "12345678Z");

        Pulsar(cut, "Rechazar documento");
        await cut.FindAll(".vd-motivo")[^1].ClickAsync(new());
        EnPantalla(cut, () => cut.Find("#vd-explicacion-rechazo").Input("Falta la firma"));
        Pulsar(cut, "Cancelar rechazo");
        Pulsar(cut, "Descartar cambios");
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));

        Direccion(cut).Should().Be(direccion);
        cut.FindComponent<VisorDocumentoValidacion>().Instance.Should().BeSameAs(visor);

        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));

        Direccion(cut).Should().Contain(DocB.ToString()).And.NotContain(DocA.ToString());
        cut.FindComponent<VisorDocumentoValidacion>().Instance.Should().NotBeSameAs(visor);
    }

    /// <summary>
    /// Pedir el archivo lo lee entero y lo registra como abierto: pasando deprisa no se pide el que no se llega a ver. El primero
    /// y el que se elige de la lista se piden al momento.
    /// </summary>
    [Theory]
    [InlineData("Siguiente (J)", "j")]
    [InlineData("Anterior (K)", "k")]
    public async Task Al_pasar_de_un_documento_a_otro_el_archivo_se_pide_tras_una_espera_y_no_si_se_sigue_de_largo(string boton, string tecla)
    {
        var ids = PrepararEmpate(4);
        if (tecla == "k") Array.Reverse(ids);
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, ids[0]));
        cut.FindAll("iframe").Should().ContainSingle("el primero se pide al momento");

        Pulsar(cut, boton);
        cut.Render(p => p.Add(x => x.Id, ids[1]));
        await cut.InvokeAsync(() => _reloj.Avanzar(VisorDocumentoValidacion.EsperaAlPasar - TimeSpan.FromMilliseconds(1)));
        cut.FindAll("iframe").Should().BeEmpty();
        cut.Find(".vdv [role=status]").TextContent.Should().Be("Cargando documento…");

        await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo(tecla));
        cut.Render(p => p.Add(x => x.Id, ids[2]));
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMilliseconds(1)));
        cut.FindAll("iframe").Should().BeEmpty("vence la espera del que se dejó atrás, que ya no se pide");

        await cut.InvokeAsync(() => _reloj.Avanzar(VisorDocumentoValidacion.EsperaAlPasar));
        Direccion(cut).Should().StartWith(cut.Find("a.vd-descargar").GetAttribute("href"));

        cut.Render(p => p.Add(x => x.Id, ids[3]));
        cut.FindAll("iframe").Should().ContainSingle("elegido de la lista o por enlace, no es de paso");

        cut.Render(p => p.Add(x => x.Id, ids[2]));
        cut.FindAll("iframe").Should().ContainSingle("volver a un documento al que antes se llegó de paso tampoco lo es");
    }

    [Fact]
    public void Un_certificado_no_se_carga_al_abrir_la_ficha_ni_al_pasar_al_siguiente()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[1] = _mediador.Cola[1] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        cut.FindAll("iframe").Should().BeEmpty();

        Pulsar(cut, "Ver certificado");
        Direccion(cut).Should().Contain(DocA.ToString());

        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
        cut.FindAll("iframe").Should().BeEmpty("abrir uno no abre el siguiente");
        cut.Find("a.vd-descargar").TextContent.Should().Be("Descargar documento");
    }

    [Fact]
    public void Volver_a_la_decision_le_da_el_foco_y_la_ayuda_de_atajos_explica_como_salir_del_documento()
    {
        var cut = Detalle(DocA);

        Pulsar(cut, "Volver a la decisión");

        cut.Find("aside.vd-lateral").GetAttribute("tabindex").Should().Be("-1");
        JSInterop.VerifyFocusAsyncInvoke();
        Pulsar(cut, "Ver atajos de teclado");
        cut.Find(".vd-atajos-visor").TextContent.Should().Contain("Pulsa Tab hasta salir del documento").And.Contain("«Volver a la decisión»");
    }

    [Fact]
    public async Task Volver_a_la_decision_sin_navegador_que_mueva_el_foco_no_tumba_la_pantalla()
    {
        var cut = Detalle(DocA);
        JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetException(new JSException("el elemento ya no está"));

        var volver = () => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Volver a la decisión").ClickAsync(new());

        await volver.Should().NotThrowAsync();
    }

    private static string Direccion(IRenderedComponent<ValidacionDocumento> cut) => cut.Find("iframe").GetAttribute("src")!;

    [Theory]
    [InlineData(ConclusionAptitud.Apto, "Apto")]
    [InlineData(ConclusionAptitud.AptoConRestricciones, "Apto con restricciones")]
    [InlineData(ConclusionAptitud.NoApto, "No apto")]
    public void El_certificado_exige_transcribir_la_conclusion_y_se_registra_sin_Deshacer(
        ConclusionAptitud conclusion, string texto)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true, TipoDocumentoNombre = "Certificado de aptitud" };
        var cut = Detalle(DocA);

        cut.Find("a.vd-descargar").GetAttribute("href")
            .Should().Be(ArchivoValidacionInboundEndpoints.Ruta(Contrato, DocA, Apertura(cut)));
        SimularVisualizacion(cut, "%PDF certificado"u8.ToArray());
        foreach (var accion in new[] { "Validar documento", "Rechazar documento", "Marcar documento incompleto" })
            cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
        ElegirConclusion(cut, conclusion.ToString());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").HasAttribute("disabled").Should().BeTrue();
        Pulsar(cut, "Validar documento");
        cut.Find("[role=dialog]").TextContent.Should().Contain($"Validar con la conclusión «{texto}»")
            .And.Contain("una copia del certificado se guardan al instante").And.Contain("no se puede deshacer").And.NotContain("rechazo");
        _mediador.Transcripciones.Should().BeEmpty();
        Confirmar(cut);

        var comando = _mediador.Transcripciones.Should().ContainSingle().Subject;
        comando.Visualizacion.Should().NotBeNull();
        comando.IdentidadVista!.CoincideCon("12345678Z").Should().BeTrue();
        (comando with { Visualizacion = null, IdentidadVista = null }).Should().Be(new RegistrarEvidenciaInboundCommand(Contrato, DocA, TipoTce, conclusion,
            new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)),
            HuellaVista: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("%PDF certificado"u8)).ToLowerInvariant()));
        _mediador.Comandos.Should().BeEmpty();
        cut.FindAll("#vd-conclusion").Should().BeEmpty();
        cut.Markup.Should().NotContain("Deshacer (");
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Equal("Conclusión registrada.");
    }

    [Theory]
    [InlineData("es-ES", false, "Decisión registrada. Se aplica pasados 10 segundos, al volver a abrir Documentos por validar.")]
    [InlineData("ca-ES", false, "Decisió registrada. S’aplica passats 10 segons, en tornar a obrir Documents per validar.")]
    [InlineData("es-ES", true, "Decisión registrada. Se aplica sola en unos segundos, aunque salgas de esta página.")]
    [InlineData("ca-ES", true, "Decisió registrada. S’aplica sola en uns segons, encara que surtis d’aquesta pàgina.")]
    public void Validar_tras_confirmar_dice_cuando_se_aplica_la_decision(string idioma, bool enServidor, string esperado) =>
        EnIdioma(idioma, () =>
        {
            _opciones.AplicarEnServidor = enServidor;
            var cut = Detalle(DocA);
            cut.Find(".vd-botones .boton-primario").Click();
            cut.Find("[role=dialog] .boton-primario").Click();

            cut.WaitForAssertion(() => cut.Markup.Should().Contain(esperado));
            _mediador.Comandos.Should().ContainSingle();
            Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
        });

    /// <summary>Lo que el servidor no toma se dice como con el servidor apagado: espera a que alguien vuelva a la cola.</summary>
    [Fact]
    public void Quien_no_es_del_Tenant_propietario_lee_que_se_aplica_al_volver_a_la_cola()
    {
        _opciones.AplicarEnServidor = true;
        _usuarioFijo.Papel = CaeManager.Application.Common.PapelActivo.Inbound;
        var cut = Detalle(DocA);
        cut.Find(".vd-botones .boton-primario").Click();
        cut.Find("[role=dialog] .boton-primario").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("al volver a abrir Documentos por validar"));
        cut.Markup.Should().NotContain("Se aplica sola");
    }

    /// <summary>Sin el sello de la sesión el servidor no la toma: queda para quien vuelva a la cola.</summary>
    [Fact]
    public void Con_una_sesion_sin_sello_se_lee_que_se_aplica_al_volver_a_la_cola()
    {
        _opciones.AplicarEnServidor = true;
        _usuarioFijo.HuellaSello = null;
        var cut = Detalle(DocA);
        cut.Find(".vd-botones .boton-primario").Click();
        cut.Find("[role=dialog] .boton-primario").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("al volver a abrir Documentos por validar"));
        cut.Markup.Should().NotContain("Se aplica sola");
    }

    [Fact]
    public void Si_se_apaga_mientras_se_guarda_se_confirma_una_vez_y_se_indica_que_hay_que_volver_a_la_cola()
    {
        _opciones.AplicarEnServidor = true;
        _mediador.AlRegistrar = () => _opciones.AplicarEnServidor = false;
        var cut = Detalle(DocA);
        cut.Find(".vd-botones .boton-primario").Click();
        cut.Find("[role=dialog] .boton-primario").Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("al volver a abrir Documentos por validar"));
        cut.Markup.Should().NotContain("Se aplica sola");
        _mediador.Registrados.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_no_se_sabe_quien_la_aplica_no_se_guarda_la_decision()
    {
        _opciones.AplicarEnServidor = true;
        _usuarioFijo.FalloAlLeerElPapel = new IOException("La base no responde.");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var fila = _mediador.Cola[0];
        var huella = await EntregarAsync(servicio, DocA);

        var validar = () => servicio.ValidarAsync(new(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) });

        await validar.Should().ThrowAsync<IOException>();
        _mediador.Comandos.Should().BeEmpty("quien valida ve el error y puede repetir");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_un_Validar_se_anuncia_como_que_se_aplica_solo(bool rechazar)
    {
        _opciones.AplicarEnServidor = true;
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var fila = _mediador.Cola[0];
        var huella = await EntregarAsync(servicio, DocA);

        var registrado = rechazar
            ? await servicio.RechazarAsync(new(Fila(DocA), "Otro", "Falta la firma.", fila.FechaEmision, fila.FechaVencimiento, huella))
            : await servicio.ValidarAsync(new(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) });

        registrado.Valor!.SeAplicaSolo.Should().Be(!rechazar);
    }

    [Fact]
    public void Sin_haber_descargado_el_certificado_no_se_valida_aunque_se_descargue_despues_de_elegir_la_conclusion()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeTrue("sin descarga no hay nada sobre lo que concluir");
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        PideRepetirLaConclusion(cut);

        _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, [1]);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeTrue("una descarga a medias no cuenta");
        SimularVisualizacion(cut, [1]);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeFalse();
        PideRepetirLaConclusion(cut);
    }

    /// <summary>
    /// La elección hecha viendo A llega al servidor cuando B ya ha terminado de descargarse, o A ha dejado de valer, y antes de que
    /// la pantalla se entere: no se liga a B.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_eleccion_que_llega_tarde_no_se_liga_al_archivo_siguiente(bool segundaEntera)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        var apertura = Apertura(cut);
        SimularVisualizacion(cut, [1]);
        var selectorDeA = cut.Find("#vd-conclusion input[value=Apto]");

        await cut.InvokeAsync(() =>
        {
            // El circuito está ocupado: el aviso de la descarga queda en cola detrás de la elección.
            Task.Run(() =>
            {
                var huella = _aperturas.Empezar(Usuario, apertura, Contrato, DocA, [2]);
                if (segundaEntera) _aperturas.Terminar(Usuario, apertura, Contrato, DocA, huella);
            }).Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            selectorDeA.Change(nameof(ConclusionAptitud.Apto));
        });

        cut.WaitForAssertion(() => cut.Find("#vd-conclusion").HasAttribute("disabled").Should().Be(!segundaEntera));
        PideRepetirLaConclusion(cut);
    }

    /// <summary>
    /// El otro orden: la pantalla ya muestra el selector de B y llega la elección que salió del selector de A. Blazor la entrega al
    /// manejador antiguo, que lleva la versión de A; bUnit no conserva ese manejador y por eso se llama directamente.
    /// </summary>
    [Fact]
    public async Task Una_eleccion_del_selector_anterior_no_vale_con_el_archivo_nuevo_ya_en_pantalla()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        var huellaDeA = await Services.GetRequiredService<IServicioValidacionInbound>().ObtenerHuellaDescargadaAsync(Fila(DocA));
        SimularVisualizacion(cut, [2]);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeFalse("control: B ya está descargado");

        await cut.InvokeAsync(() => cut.Instance.ElegirConclusionAsync(nameof(ConclusionAptitud.Apto), Fila(DocA), huellaDeA));

        PideRepetirLaConclusion(cut);
    }

    [Fact]
    public void Descargar_otra_vez_el_mismo_archivo_conserva_la_conclusion_y_otra_pantalla_no_la_toca()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));

        Pulsar(cut, "Ver certificado");
        var visor = Direccion(cut);
        EntregarAlVisor(cut, [1]);
        SimularVisualizacion(cut, [1]);
        var otra = Guid.NewGuid();
        _aperturas.Terminar(Usuario, otra, Contrato, DocA, _aperturas.Empezar(Usuario, otra, Contrato, DocA, [2]));
        Direccion(cut).Should().Be(visor, "sigue siendo el mismo archivo: no se pide otra vez");

        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.Transcripciones.Should().ContainSingle();
    }

    /// <summary>
    /// A descargado y conclusión elegida; el archivo pasa a B. Ni con la descarga de B cortada ni con B entero vale la conclusión
    /// de A: la pantalla la borra, y el servidor la rechaza aunque la pantalla no lo haga.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_conclusion_elegida_con_un_archivo_no_vale_para_el_siguiente(bool segundaEntera, bool conElDialogoAbierto)
    {
        byte[] a = [1, 2, 3], b = [4, 5, 6];
        var fila = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[0] = fila;
        var cut = Detalle(DocA);
        Pulsar(cut, "Ver certificado");
        EntregarAlVisor(cut, a);
        cut.FindAll("iframe").Should().ContainSingle("la primera entrega es la del propio visor");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var huellaDeA = await servicio.ObtenerHuellaDescargadaAsync(Fila(DocA));
        huellaDeA.Should().NotBeNull();
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        if (conElDialogoAbierto)
            Pulsar(cut, "Validar documento");

        if (segundaEntera)
            SimularVisualizacion(cut, b);
        else
            _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, b);
        (await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [],
            ConclusionAptitud.Apto, huellaDeA)
        { IdentidadVista = new(fila.Identificador) })).RepetirConclusion.Should().BeTrue();
        // El aviso de la descarga borra la conclusión y cierra el diálogo, sin esperar a que se pulse nada.
        PideRepetirLaConclusion(cut);
        cut.FindAll("iframe").Should().BeEmpty("el visor enseñaba A y la conclusión se elegiría mirándolo");
        Pulsar(cut, "Ver certificado");

        EntregarAlVisor(cut, b);
        cut.FindAll("iframe").Should().ContainSingle();
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var comando = _mediador.Transcripciones.Should().ContainSingle().Subject;
        comando.Conclusion.Should().Be(ConclusionAptitud.NoApto);
        comando.HuellaVista.Should().Be(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant());
    }

    /// <summary>Se descarga A, el original pasa a B y «Ver certificado» pide B: es el propio visor quien trae el archivo nuevo.</summary>
    [Fact]
    public void Ver_el_certificado_que_cambio_tras_descargarlo_lo_ensena_a_la_primera()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        Pulsar(cut, "Ver certificado");
        var visor = Direccion(cut);

        EntregarAlVisor(cut, [2]);

        Direccion(cut).Should().Be(visor, "enseña el archivo nuevo: ni se cierra ni se pide otra vez");
        PideRepetirLaConclusion(cut);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));
        Direccion(cut).Should().Be(visor);
    }

    /// <summary>El visor todavía recibe A cuando se descarga B: aunque A no haya terminado, lo que se ve ya no es lo último entregado.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Otro_archivo_descargado_mientras_el_visor_recibe_el_suyo_retira_el_visor(bool avisoDelVisorTardio)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        Pulsar(cut, "Ver certificado");
        var visor = VisorDe(cut);
        var huella = _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, [1]);
        if (!avisoDelVisorTardio) _aperturas.AvisarAlVisor(visor, EntregaAlVisor.Empezada, huella);

        SimularVisualizacion(cut, [2]);
        if (avisoDelVisorTardio) _aperturas.AvisarAlVisor(visor, EntregaAlVisor.Empezada, huella);

        cut.FindAll("iframe").Should().BeEmpty();
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Ver certificado");
    }

    /// <summary>La descarga de A empieza antes que el visor, que pide y recibe B, y termina después: la huella vuelve a ser la de A.</summary>
    [Fact]
    public void Una_descarga_anterior_que_termina_despues_retira_el_visor_que_ensena_otro_archivo()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        var apertura = Apertura(cut);
        var huellaDeA = _aperturas.Empezar(Usuario, apertura, Contrato, DocA, [1]);
        Pulsar(cut, "Ver certificado");
        EntregarAlVisor(cut, [2]);
        cut.FindAll("iframe").Should().ContainSingle();

        _aperturas.Terminar(Usuario, apertura, Contrato, DocA, huellaDeA);

        cut.FindAll("iframe").Should().BeEmpty("la conclusión se ligaría a A y el visor enseña B");
    }

    /// <summary>Tras el veredicto la pantalla ya no sigue las descargas del documento, pero el certificado se puede volver a ver.</summary>
    [Fact]
    public void Un_certificado_ya_validado_se_puede_ver_sin_que_el_visor_se_cierre()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        Pulsar(cut, "Validar documento");
        _mediador.Cola.RemoveAt(0); // Con el veredicto registrado, la cola real ya no lo trae.
        Confirmar(cut);
        _mediador.Transcripciones.Should().ContainSingle();
        Pulsar(cut, "Ver certificado");
        var visor = Direccion(cut);

        EntregarAlVisor(cut, [1]);
        Direccion(cut).Should().Be(visor);
        SimularVisualizacion(cut, [1]);

        Direccion(cut).Should().Be(visor);
    }

    [Fact]
    public void Si_el_original_cambio_tras_la_descarga_el_rechazo_del_Command_borra_la_conclusion()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.OriginalNoExaminado);
        var cut = Detalle(DocA);
        Pulsar(cut, "Ver certificado");
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Transcripciones.Should().ContainSingle();
        _mediador.Transcripciones.Clear();
        PideRepetirLaConclusion(cut);
        cut.FindAll("iframe").Should().BeEmpty("lo que enseñaba el visor ya no es el original");
        Pulsar(cut, "Ver certificado");
        cut.FindAll("iframe").Should().ContainSingle();
    }

    private static string HuellaDe(byte[] contenido) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contenido)).ToLowerInvariant();

    /// <summary>Prepara la decisión hasta el paso anterior a enviarla.</summary>
    private static async Task Preparar(IRenderedComponent<ValidacionDocumento> cut, string accion)
    {
        Pulsar(cut, accion);
        if (accion == "Validar documento") return;
        await Elegir(cut, accion == "Rechazar documento" ? "Datos erróneos" : "Falta un anexo");
        EnPantalla(cut, () => cut.Find("textarea").Input("Revisa la segunda página."));
    }

    private Task Enviar(IRenderedComponent<ValidacionDocumento> cut, string accion) =>
        accion == "Validar documento"
            ? cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).ClickAsync(new())
            : PulsarYEsperar(cut, accion);

    private const string PideRevisarElArchivo = "El archivo del documento ya no es el que habías recibido. Revisa el actual y vuelve a decidir.";
    private const string AvisaDeOtroArchivo = "Ha llegado un archivo nuevo del documento. Revísalo antes de decidir.";
    private const string PideTerminarLaDescarga = "No consta que esta pantalla haya recibido el documento entero. Vuelve a abrirlo en el visor, revísalo y decide.";

    [Theory]
    [InlineData("Validar documento")]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar documento incompleto")]
    public async Task Cada_decision_lleva_la_huella_del_archivo_entregado(string accion)
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        await Preparar(cut, accion);
        await Enviar(cut, accion);

        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([1]));
    }

    /// <summary>Sin pedir, a medias o servido por otra instancia: no consta que se recibiera, y ninguna de las tres decisiones se admite.</summary>
    [Theory]
    [InlineData("es-ES", false)]
    [InlineData("es-ES", true)]
    [InlineData("ca-ES", false)]
    public void Los_botones_esperan_al_archivo_entero_y_dicen_por_que(string idioma, bool aMedias) =>
        EnIdioma(idioma, () =>
        {
            var cut = Detalle(DocA, entregado: false);
            if (aMedias) _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, [1]);
            var botones = () => cut.FindAll(".vd-botones button").Take(3).ToList();

            botones().Should().HaveCount(3).And.OnlyContain(b => b.HasAttribute("disabled") && b.GetAttribute("aria-describedby") == "vd-sin-validar");
            cut.FindAll(".vd-botones p").Should().ContainSingle().Which.TextContent.Should().Be(idioma == "ca-ES"
                ? "Per decidir cal el document sencer. Espera que es mostri al visor; si no arriba, recarrega la pàgina; si continua igual, avisa el suport."
                : "Para decidir hace falta el documento entero. Espera a que se muestre en el visor; si no llega, recarga la página; si sigue igual, avisa a soporte.");

            cut.Find(".vd-solo-lectores[role=status]").TextContent.Should().BeEmpty();

            EntregarAlVisor(cut, [1]);
            cut.Find(".vd-solo-lectores[role=status]").TextContent.Should().Be(idioma == "ca-ES" ? "Document rebut." : "Documento recibido.");
            botones().Should().OnlyContain(b => !b.HasAttribute("disabled") && !b.HasAttribute("aria-describedby"));
            cut.FindAll(".vd-botones p").Should().BeEmpty();
        });

    [Theory]
    [InlineData("v")]
    [InlineData("r")]
    [InlineData("i")]
    public async Task Los_atajos_tampoco_deciden_sin_el_archivo(string tecla)
    {
        var cut = Detalle(DocA, entregado: false);

        await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo(tecla));

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("textarea").Should().BeEmpty();
        _mediador.Comandos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_servicio_rechaza_las_tres_decisiones_si_no_consta_la_entrega(bool conHuella)
    {
        Detalle(DocA, entregado: false);
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var fila = _mediador.Cola[0];
        var huella = conHuella ? HuellaDe([1]) : null;

        RespuestaValidacion<VeredictoRegistrado>[] respuestas =
        [
            await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) }),
            await servicio.RechazarAsync(new SolicitudRechazar(Fila(DocA), "Datos erróneos", "Revisa la fecha.", fila.FechaEmision, fila.FechaVencimiento, huella)),
            await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(Fila(DocA), "Falta un anexo", "El segundo.", fila.FechaEmision, fila.FechaVencimiento, huella)),
        ];

        respuestas.Should().OnlyContain(r => !r.Aceptada && r.Mensaje == PideTerminarLaDescarga);
        _mediador.Comandos.Should().BeEmpty();
    }

    /// <summary>Lo que se ve tiene que ser lo último entregado: si se descarga otro archivo, el visor lo pide otra vez y se queda quieto al recibirlo.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_visor_se_renueva_si_se_descarga_otro_archivo_y_no_si_es_el_mismo(bool otroArchivo)
    {
        var cut = Detalle(DocA, entregado: false);
        EntregarAlVisor(cut, [1]);
        var direccion = Direccion(cut);

        SimularVisualizacion(cut, otroArchivo ? [2] : [1]);
        (Direccion(cut) == direccion).Should().Be(!otroArchivo);

        direccion = Direccion(cut);
        EntregarAlVisor(cut, otroArchivo ? [2] : [1]);
        Direccion(cut).Should().Be(direccion, "ya enseña lo último entregado");
    }

    /// <summary>El servidor dice que el original es otro: se relee, se conserva el borrador y no se admite otra decisión sin el archivo nuevo.</summary>
    [Theory]
    [InlineData("Validar documento")]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar documento incompleto")]
    public async Task Si_el_original_es_otro_archivo_se_vuelve_a_decidir_con_el_nuevo(string accion)
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        await Preparar(cut, accion);
        _mediador.Respuesta = Result.Fallo<Guid>(VeredictoInboundErrores.ArchivoNoExaminado);
        var lecturas = _mediador.Consultas;
        await Enviar(cut, accion);
        Avisos.Should().Equal(PideRevisarElArchivo);
        _mediador.Consultas.Should().BeGreaterThan(lecturas, "se relee el original");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        if (accion != "Validar documento") cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");

        // Sin el archivo nuevo, la decisión sigue siendo sobre el anterior: el servidor la vuelve a rechazar.
        if (accion == "Validar documento") Pulsar(cut, accion);
        await Enviar(cut, accion);
        _mediador.Comandos.Select(c => c.HuellaVista).Should().Equal(HuellaDe([1]), HuellaDe([1]));

        SimularVisualizacion(cut, [2]);
        Avisos.Last().Should().Be(accion == "Validar documento" ? PideRevisarElArchivo : AvisaDeOtroArchivo);
        _mediador.Respuesta = Result.Exito(Guid.NewGuid());
        if (accion == "Validar documento") Pulsar(cut, accion);
        await Enviar(cut, accion);
        _mediador.Comandos.Should().HaveCount(3);
        _mediador.Comandos.Last().HuellaVista.Should().Be(HuellaDe([2]));
    }

    [Theory]
    [InlineData("Validar documento")]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar documento incompleto")]
    public async Task Al_llegar_otro_archivo_con_la_decision_a_medias_se_avisa_y_se_confirma_otra_vez(string accion)
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        await Preparar(cut, accion);

        SimularVisualizacion(cut, [2]);

        Avisos.Should().Equal(AvisaDeOtroArchivo);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        // Una confirmación que ya venía de camino cuando se cerró el diálogo.
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
        _mediador.Comandos.Should().BeEmpty();
        if (accion == "Validar documento") Pulsar(cut, accion);
        else cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        await Enviar(cut, accion);
        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([2]));
    }

    [Fact]
    public async Task El_servicio_no_admite_una_huella_que_no_es_la_ultima_entregada_ni_olvida_la_que_hubo()
    {
        var cut = Detalle(DocA);
        var fila = _mediador.Cola[0];
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        Task<RespuestaValidacion<VeredictoRegistrado>> Validar(string? huella) => servicio.ValidarAsync(
            new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) });
        SimularVisualizacion(cut, [1]);

        (await Validar(null)).Mensaje.Should().Be(AvisaDeOtroArchivo);
        (await Validar(HuellaDe([2]))).Mensaje.Should().Be(AvisaDeOtroArchivo);
        // Con otra entrega a medias, la decisión sigue ligada a la que se recibió entera.
        _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, [2]);
        (await Validar(null)).Mensaje.Should().Be(AvisaDeOtroArchivo);
        _mediador.Comandos.Should().BeEmpty();
        (await Validar(HuellaDe([1]))).Aceptada.Should().BeTrue();
        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([1]));
    }

    /// <summary>El registro común caduca; la pantalla que recibió el archivo no tiene que volver a pedirlo.</summary>
    [Fact]
    public async Task Lo_recibido_sigue_valiendo_en_la_pantalla_aunque_caduque_el_registro_comun()
    {
        var cut = Detalle(DocA);
        var comun = (Microsoft.Extensions.Caching.Memory.MemoryCache)typeof(AperturasValidacionInbound)
            .GetField("_huellas", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_aperturas)!;
        comun.Clear();
        _aperturas.Entregada(Usuario, Apertura(cut), DocA).Should().BeNull("control: ya no consta en el registro común");

        await Preparar(cut, "Rechazar documento");
        await Enviar(cut, "Rechazar documento");

        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([1]));
    }

    [Theory]
    [InlineData("Validar documento")]
    [InlineData("Rechazar documento")]
    public async Task Un_archivo_que_llega_durante_el_envio_no_cambia_lo_enviado_y_cuenta_para_la_decision_siguiente(string accion)
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        await Preparar(cut, accion);
        _mediador.AlRegistrar = () => SimularVisualizacion(cut, [2]);
        _mediador.Respuesta = Result.Fallo<Guid>(VeredictoInboundErrores.ArchivoNoExaminado);
        await Enviar(cut, accion);
        Avisos.Should().Equal(PideRevisarElArchivo);

        _mediador.AlRegistrar = null;
        _mediador.Respuesta = Result.Exito(Guid.NewGuid());
        if (accion == "Validar documento") Pulsar(cut, accion);
        await Enviar(cut, accion);
        _mediador.Comandos.Select(c => c.HuellaVista).Should().Equal(HuellaDe([1]), HuellaDe([2]));
    }

    /// <summary>Otra pestaña, una recarga o un circuito nuevo: otro servicio del mismo usuario, con el mismo registro de aperturas.</summary>
    [Fact]
    public async Task En_otra_pantalla_del_mismo_usuario_se_vuelve_a_descargar_antes_de_decidir()
    {
        var cut = Detalle(DocA);
        using var ambito = Services.CreateScope();
        var otra = ambito.ServiceProvider.GetRequiredService<IServicioValidacionInbound>();
        var fila = _mediador.Cola[0];
        var documento = (await otra.ObtenerDocumentoAsync(Fila(DocA))).Valor!;
        var apertura = Guid.Parse(documento.UrlDescarga[(documento.UrlDescarga.IndexOf('=') + 1)..]);
        apertura.Should().NotBe(Apertura(cut), "control: es otra pantalla");
        Task<RespuestaValidacion<VeredictoRegistrado>> Rechazar(Guid documentoId, string? huella) => otra.RechazarAsync(
            new SolicitudRechazar(Fila(documentoId), "Datos erróneos", "Revisa la fecha.", fila.FechaEmision, fila.FechaVencimiento, huella));

        (await Rechazar(DocA, null)).Mensaje.Should().Be(PideTerminarLaDescarga);
        _mediador.Comandos.Should().BeEmpty();
        _aperturas.Terminar(Usuario, apertura, Contrato, DocA, _aperturas.Empezar(Usuario, apertura, Contrato, DocA, [2]));
        (await Rechazar(DocA, await otra.ObtenerHuellaEntregadaAsync(Fila(DocA)))).Aceptada.Should().BeTrue();
        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([2]));
        await otra.ObtenerColaAsync();
        (await Rechazar(DocB, null)).Mensaje.Should().Be(PideTerminarLaDescarga, "lo recibido de un documento no cuenta para otro");
    }

    /// <summary>El mismo Documento original, pendiente en dos contratos de acceso.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_recibido_por_un_contrato_cuenta_en_la_fila_del_otro(bool otraPantalla)
    {
        var otroContrato = Guid.NewGuid();
        _mediador.Cola.Add(_mediador.Cola[0] with { ContratoAccesoId = otroContrato });
        var filaDelOtro = ServicioValidacionInboundConBackend.IdDeFila(otroContrato, DocA);
        SimularVisualizacion(Detalle(DocA), [1]);

        using var ambito = Services.CreateScope();
        var servicio = (otraPantalla ? ambito.ServiceProvider : Services).GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerDocumentoAsync(filaDelOtro);
        var entregado = await servicio.ObtenerHuellaEntregadaAsync(filaDelOtro);

        entregado.Should().Be(otraPantalla ? null : HuellaDe([1]));
    }

    [Fact]
    public void Una_entrega_completada_viendo_otro_documento_cuenta_al_volver()
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
        SimularVisualizacion(cut, [2]);
        _aperturas.Empezar(Usuario, Apertura(cut), Contrato, DocA, [3]);
        cut.Render(p => p.Add(x => x.Id, Fila(DocA)));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Comandos.Should().ContainSingle().Which.HuellaVista.Should().Be(HuellaDe([2]));
    }

    [Fact]
    public async Task La_huella_recibida_sigue_valiendo_al_deshacer()
    {
        var cut = Detalle(DocA);
        await PulsarYEsperar(cut, "Validar documento");
        await ConfirmarYEsperar(cut);
        await DeshacerAviso(cut);
        await PulsarYEsperar(cut, "Validar documento");
        await ConfirmarYEsperar(cut);

        _mediador.Comandos.Select(c => c.HuellaVista).Should().Equal(HuellaDe([1]), HuellaDe([1]));
    }

    [Fact]
    public void Lo_que_recibio_otro_usuario_no_cuenta()
    {
        var cut = Detalle(DocA, entregado: false);
        var otro = Guid.NewGuid();
        _aperturas.Terminar(otro, Apertura(cut), Contrato, DocA, _aperturas.Empezar(otro, Apertura(cut), Contrato, DocA, [1]));

        cut.FindAll(".vd-botones button").Take(3).Should().OnlyContain(b => b.HasAttribute("disabled"));
    }

    [Fact]
    public void Volver_al_documento_conserva_la_huella_y_no_la_mezcla_con_la_de_otro()
    {
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
        SimularVisualizacion(cut, [2], DocB);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        cut.Render(p => p.Add(x => x.Id, Fila(DocA)));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Comandos.Select(c => (c.DocumentoOrigenId, c.HuellaVista)).Should().Equal((DocB, HuellaDe([2])), (DocA, HuellaDe([1])));
    }

    private static Guid Apertura(IRenderedComponent<ValidacionDocumento> cut)
    {
        var enlace = cut.Find("a.vd-descargar").GetAttribute("href")!;
        return Guid.Parse(enlace[(enlace.IndexOf('=') + 1)..]);
    }

    private static Guid VisorDe(IRenderedComponent<ValidacionDocumento> cut)
    {
        var direccion = Direccion(cut);
        return Guid.Parse(direccion[(direccion.IndexOf("&visor=", StringComparison.Ordinal) + "&visor=".Length)..direccion.IndexOf('#')]);
    }

    // El servidor entrega el original, el marco carga y la persona confirma su lectura.
    private void EntregarAlVisor(IRenderedComponent<ValidacionDocumento> cut, byte[] contenido)
    {
        var (visor, apertura) = (VisorDe(cut), Apertura(cut));
        EnPantalla(cut, () =>
        {
            var huella = _aperturas.Empezar(Usuario, apertura, Contrato, DocA, contenido);
            var completar = _aperturas.PrepararVisor(visor, Usuario, apertura, DocA, huella);
            _aperturas.AvisarAlVisor(visor, EntregaAlVisor.Empezada, huella);
            _aperturas.Terminar(Usuario, apertura, Contrato, DocA, huella);
            completar();
            _aperturas.ConfirmarCargaDelMarco(visor, huella);
            _aperturas.ConfirmarLectura(visor, huella).Should().BeTrue();
        });
    }

    private void SimularVisualizacion(IRenderedComponent<ValidacionDocumento> cut, byte[] contenido, Guid? documento = null) =>
        EnPantalla(cut, () => VerEnPantalla(Apertura(cut), documento ?? DocA, contenido));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validar_y_devolver_esperan_la_confirmacion_del_original_en_el_visor(bool certificado)
    {
        JSInterop.SetupModule("./js/visor-validacion-inbound.js").Setup<bool>("contenidoVisible", _ => true).SetResult(true);
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = certificado };
        var cut = Detalle(DocA, entregado: false);
        if (certificado) Pulsar(cut, "Ver certificado");
        var visor = VisorDe(cut);
        var apertura = Apertura(cut);
        var huella = _aperturas.Empezar(Usuario, apertura, Contrato, DocA, [1]);
        var terminar = _aperturas.PrepararVisor(visor, Usuario, apertura, DocA, huella);
        await cut.InvokeAsync(() => _aperturas.AvisarAlVisor(visor, EntregaAlVisor.Empezada, huella));
        await cut.InvokeAsync(() => _aperturas.Terminar(Usuario, apertura, Contrato, DocA, huella));
        terminar();
        await cut.Find(".vdv iframe").TriggerEventAsync("onload", EventArgs.Empty);
        const string confirmar = "Confirmo que he visto el documento completo";
        var selector = certificado ? "[data-devolucion]" : ".vd-botones .boton-primario";
        cut.Find(selector).HasAttribute("disabled").Should().BeTrue();
        if (certificado)
        {
            var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
            var fila = _mediador.Cola[0];
            var solicitud = new SolicitudDevolverCertificado(Fila(DocA), MotivoDevolucionCertificado.FechaEmision,
                fila.FechaEmision, fila.FechaVencimiento, huella, true);
            (await servicio.DevolverCertificadoAsync(solicitud)).Aceptada.Should().BeFalse();
            _mediador.Transcripciones.Should().BeEmpty();
        }
        Pulsar(cut, confirmar);
        await cut.WaitForAssertionAsync(() => cut.Find(selector).HasAttribute("disabled").Should().BeFalse());
        if (certificado)
        {
            cut.Find("[data-devolucion] input[value=FechaEmision]").Change("FechaEmision");
            cut.Find("[data-devolucion] button").HasAttribute("disabled").Should().BeTrue();
            cut.Find("[data-devolucion] input[type=checkbox]").Change(true);
            cut.Find("[data-devolucion] button").Click();
            await cut.WaitForAssertionAsync(() => _mediador.Transcripciones.Should().ContainSingle());
            _mediador.Transcripciones.Single().Visualizacion.Should().NotBeNull();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_confirmar_la_apertura_se_oculta_solo_la_devolucion_y_se_relee_al_abrir(bool falla)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _devoluciones.Abierta = false;
        _devoluciones.Fallo = falla ? new InvalidOperationException() : null;
        var cut = Detalle(DocA);

        cut.FindAll("[data-devolucion]").Should().BeEmpty();
        cut.Find("#vd-ayuda-fechas").TextContent.Should().Contain("no lo valides").And.NotContain("Puedes devolverlo");
        cut.FindAll("#vd-conclusion input").Should().NotBeEmpty();

        _devoluciones.Fallo = null;
        _devoluciones.Abierta = true;
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        (await servicio.ObtenerDocumentoAsync(Fila(DocA))).Valor!.DevolucionAbierta.Should().BeTrue();
    }

    [Fact]
    public async Task Al_comprobar_la_devolucion_se_propagan_las_cancelaciones_y_las_denegaciones()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        Exception[] fallos = [new OperationCanceledException(), new UnauthorizedAccessException(),
            new AccesoListadoDenegadoException(), new ActoExcluidoDelEncargoException(nameof(ObtenerColaValidacionInboundQuery))];

        foreach (var fallo in fallos)
        {
            _devoluciones.Fallo = fallo;
            var recibido = await Record.ExceptionAsync(() => servicio.ObtenerDocumentoAsync(Fila(DocA)));
            recibido.Should().BeSameAs(fallo);
        }
    }

    [Fact]
    public void La_devolucion_por_fechas_no_admite_texto_libre_ni_envia_conclusion()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        cut.FindAll("[data-devolucion] textarea, [data-devolucion] input[type=text]").Should().BeEmpty();
        cut.Find("[data-devolucion] input[value=FechaEmision]").Change("FechaEmision");
        cut.Find("[data-devolucion] button").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[data-devolucion] input[type=checkbox]").Change(true);
        cut.Find("[data-devolucion] button").Click();
        cut.WaitForAssertion(() => _mediador.Transcripciones.Should().ContainSingle());
        var comando = _mediador.Transcripciones.Single();
        comando.Conclusion.Should().BeNull();
        comando.Rechazo.Should().BeNull();
        comando.Devolucion.Should().Be(new DevolucionCertificadoInbound(MotivoDevolucionCertificado.FechaEmision, true));
    }

    [Fact]
    public void El_primario_con_identidad_discrepante_abre_el_rechazo_sin_emitir_veredicto()
    {
        var cut = Detalle(DocA);
        cut.Find("[data-incumplimientos] input[value=Identidad]").Change(true);
        cut.FindAll(".vd-botones .boton-primario").Single().Click();

        cut.Find("#vd-formulario-rechazo").GetAttribute("tabindex").Should().Be("-1");
        cut.FindAll(".vd-botones .boton-primario").Should().BeEmpty();
        cut.Find(".vd-botones .boton-destructivo").TextContent.Trim().Should().Be("Rechazar documento");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public void La_discrepancia_prioriza_rechazar_y_solo_la_confirmacion_expresa_permite_validar()
    {
        var cut = Detalle(DocA);
        cut.FindAll("[data-incumplimientos] input:checked").Should().BeEmpty();
        cut.Find("[data-incumplimientos] input[value=Identidad]").Change(true);
        cut.Find(".vd-botones .boton-primario").TextContent.Trim().Should().Be("Rechazar documento");
        Pulsar(cut, "Validar documento");
        _mediador.Comandos.Should().BeEmpty();
        var confirmar = cut.Find("[role=dialog] .boton-primario");
        confirmar.TextContent.Trim().Should().Be("Validar pese a la diferencia de identidad");
        confirmar.Click();
        cut.WaitForAssertion(() => _mediador.Comandos.Should().ContainSingle());
        _mediador.Comandos.Single().Revision.Should().Be(new RevisionValidacionInbound(FallosValidacionInbound.Identidad, true));
    }

    [Fact]
    public void El_historial_muestra_los_fallos_de_la_revision_anterior_sin_marcarlos_en_la_sustitucion()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with
        {
            Anteriores = [new AntecedenteValidacionInboundDto(DateTime.UtcNow, EstadoEvidenciaInbound.Rechazada,
                CausaRechazoEvidenciaInbound.Ilegible, new DateOnly(2026, 1, 1))
            {
                RevisionInicial = new RevisionValidacionInbound(FallosValidacionInbound.Integridad | FallosValidacionInbound.Legibilidad, false)
            }]
        };
        var cut = Detalle(DocA);
        cut.FindAll("[data-revisiones] .vd-destino").Select(s => s.TextContent.Trim())
            .Should().Equal("Todas las páginas y anexos", "Legibilidad");
        cut.FindAll("[data-incumplimientos] input:checked").Should().BeEmpty();
    }

    private void VerEnPantalla(Guid apertura, Guid documento, byte[] contenido)
    {
        var visor = Guid.NewGuid();
        var huella = _aperturas.Empezar(Usuario, apertura, Contrato, documento, contenido);
        var completar = _aperturas.PrepararVisor(visor, Usuario, apertura, documento, huella);
        _aperturas.Terminar(Usuario, apertura, Contrato, documento, huella);
        completar();
        _aperturas.ConfirmarCargaDelMarco(visor, huella);
        _aperturas.ConfirmarLectura(visor, huella).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descargar_sin_ver_o_interrumpir_la_carga_deja_pendiente_el_documento(bool certificado)
    {
        var fila = _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = certificado };
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var url = (await servicio.ObtenerDocumentoAsync(Fila(DocA))).Valor!.UrlDescarga;
        var apertura = Guid.Parse(url[(url.IndexOf('=') + 1)..]);
        var huella = _aperturas.Empezar(Usuario, apertura, Contrato, DocA, [1]);
        _aperturas.Terminar(Usuario, apertura, Contrato, DocA, huella);
        var solicitud = new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [],
            certificado ? ConclusionAptitud.Apto : null, certificado ? huella : null, huella)
        { IdentidadVista = new(fila.Identificador) };
        (await servicio.ValidarAsync(solicitud)).Aceptada.Should().BeFalse();
        var visor = Guid.NewGuid();
        var completar = _aperturas.PrepararVisor(visor, Usuario, apertura, DocA, huella);
        _aperturas.ConfirmarCargaDelMarco(visor, huella);
        _aperturas.ConfirmarLectura(visor, huella).Should().BeFalse();
        (await servicio.ValidarAsync(solicitud)).Aceptada.Should().BeFalse();
        _mediador.Comandos.Should().BeEmpty();
        completar();
        (await servicio.ValidarAsync(solicitud)).Aceptada.Should().BeFalse();
        _mediador.Comandos.Should().BeEmpty();
        _mediador.Transcripciones.Should().BeEmpty();
        _aperturas.ConfirmarLectura(visor, huella).Should().BeTrue();
        (await servicio.ValidarAsync(solicitud)).Aceptada.Should().BeTrue();
    }

    private void PideRepetirLaConclusion(IRenderedComponent<ValidacionDocumento> cut)
    {
        _mediador.Transcripciones.Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje)
            .Should().Contain(m => m.Contains("no se ha abierto o descargado entero") && m.Contains("vuelve a elegir la conclusión"));
    }

    [Fact]
    public async Task El_certificado_bloquea_Incompleto_por_boton_atajo_y_servicio_incluso_con_conclusion_elegida()
    {
        var fila = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[0] = fila;
        var cut = Detalle(DocA);
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("i"));
        cut.FindAll("#vd-explicacion-incompleto").Should().BeEmpty();
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("i"));
        cut.FindAll("#vd-explicacion-incompleto").Should().BeEmpty();

        var boton = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Marcar documento incompleto");
        boton.HasAttribute("disabled").Should().BeTrue();
        boton.GetAttribute("aria-describedby").Should().Be("vd-incompleto-no-disponible");
        var motivo = cut.Find("#vd-incompleto-no-disponible").TextContent;
        motivo.Should().Be("Los certificados de aptitud no se pueden marcar como incompletos.");

        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var resultado = await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(
            Fila(DocA), "Falta un anexo", "El segundo.", fila.FechaEmision, fila.FechaVencimiento));
        resultado.Should().Be(RespuestaValidacion<VeredictoRegistrado>.Rechazada(motivo));
        _mediador.Comandos.Should().BeEmpty();
        _mediador.Transcripciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_ayuda_solo_ofrece_R_e_I_si_el_documento_admite_ambas_acciones(bool soloConclusion)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = soloConclusion };
        var cut = Detalle(DocA);
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;

        await cut.InvokeAsync(() => atajos.RecibirAtajo("?"));

        var teclas = cut.FindAll(".vd-atajos kbd").Select(k => k.TextContent).ToArray();
        teclas.Should().Contain("V").And.NotContain("E");
        teclas.Contains("R").Should().Be(!soloConclusion);
        teclas.Contains("I").Should().Be(!soloConclusion);
    }

    [Theory]
    [InlineData("es-ES", "Para validar, abre el certificado", "Para validar, elige la conclusión de aptitud.",
        "Este certificado no se puede rechazar ni marcar como incompleto.")]
    [InlineData("ca-ES", "Per validar, obre el certificat", "Per validar, tria la conclusió d'aptitud.",
        "Aquest certificat no es pot rebutjar ni marcar com a incomplet.")]
    public void Los_motivos_preceden_a_la_conclusion_del_certificado_y_describen_la_decision(string idioma, string sinVer, string sinConclusion, string soloValidar) =>
        EnIdioma(idioma, () =>
        {
            _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
            var cut = Detalle(DocA);
            cut.FindAll(".vd-pie-decision .vd-motivos-decision").Should().BeEmpty();
            cut.Find(".vd-decision-scroll .vd-motivos-decision + #vd-conclusion");
            cut.FindAll("#vd-sin-validar, #vd-solo-validar").Should().HaveCount(2);
            string[] Motivos() => [.. cut.FindAll(".vd-decision-scroll .vd-motivos-decision p").Select(p => p.TextContent)];
            var validar = () => cut.Find(".vd-botones .boton-primario");

            Motivos().Should().HaveCount(2);
            Motivos()[0].Should().StartWith(sinVer);
            validar().GetAttribute("aria-describedby").Should().Be("vd-sin-validar");

            SimularVisualizacion(cut, [1]);
            Motivos().Should().Equal(sinConclusion, soloValidar);
            cut.Find("#vd-sin-validar").TextContent.Should().Be(sinConclusion);

            ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
            validar().HasAttribute("disabled").Should().BeFalse();
            validar().HasAttribute("aria-describedby").Should().BeFalse();
            Motivos().Should().Equal(soloValidar);
        });

    [Fact]
    public void La_barra_de_botones_no_da_motivos_cuando_se_puede_decidir() =>
        Detalle(DocA).FindAll(".vd-botones p").Should().BeEmpty();

    [Theory]
    [InlineData(true, "Lo subiste tú: lo valida otra persona.")]
    [InlineData(false, "Para validar, abre el certificado en el visor, revísalo y elige después su conclusión.")]
    public void La_conclusion_no_pasa_al_siguiente_certificado_y_quien_lo_subio_no_lo_valida(bool propio, string ayuda)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[1] = _mediador.Cola[1] with { SoloConclusionAptitud = true, SubidoPorQuienValida = propio };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));

        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));

        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeTrue("este todavía no se ha descargado");
        cut.Find(".vd-decision-scroll .vd-motivos-decision #vd-sin-validar").TextContent.Should().Be(ayuda);
        SimularVisualizacion(cut, [1], DocB);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().Be(propio);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").HasAttribute("disabled").Should().BeTrue();
    }

    [Theory]
    [InlineData(false, "No se puede validar con estas fechas.")]
    [InlineData(true, "Lo subiste tú: lo valida otra persona.")]
    public void Un_certificado_con_vencimiento_anterior_a_la_emision_impide_elegir_la_conclusion_y_validar(bool propio, string ayuda)
    {
        var original = _mediador.Cola[0];
        _mediador.Cola[0] = original with
        {
            SoloConclusionAptitud = true,
            SubidoPorQuienValida = propio,
            FechaVencimiento = original.FechaEmision.AddDays(-1),
        };
        var cut = Detalle(DocA);

        cut.Find("[aria-labelledby=vd-fechas] [role=alert]").TextContent.Should().Be("El vencimiento no puede ser anterior a la emisión.");
        cut.Find(".vd-decision-scroll .vd-motivos-decision #vd-sin-validar").TextContent.Should().Be(ayuda);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("#vd-conclusion input[type=radio]").Should().HaveCount(3);
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Con_fechas_invertidas_se_pide_corregir_el_original_y_se_puede_volver_a_la_cola()
    {
        var original = _mediador.Cola[0];
        _mediador.Cola[0] = original with { FechaVencimiento = original.FechaEmision.AddDays(-1) };
        var cut = Detalle(DocA);

        cut.Find("#vd-ayuda-fechas").TextContent.Should().Contain("se corrijan las fechas en el documento original")
            .And.NotContain("Rechazar").And.NotContain("Marcar documento incompleto");
        cut.Find(".vd-acciones a[href='/inbound/validacion']").TextContent.Should().Contain("Volver a Documentos por validar");
        foreach (var accion in new[] { "Validar documento", "Rechazar documento", "Marcar documento incompleto" })
            cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".vd-botones p").Select(p => p.TextContent).Should().Equal("No se puede validar con estas fechas.",
            "No se puede registrar ninguna decisión hasta que se corrijan las fechas en el documento original.");
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;
        foreach (var tecla in new[] { "v", "r", "i" })
            await cut.InvokeAsync(() => atajos.RecibirAtajo(tecla));
        cut.FindAll("textarea, [role=dialog]").Should().BeEmpty();
        _mediador.Comandos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "La fecha de emisión no puede ser futura.")]
    [InlineData("ca-ES", "La data d'emissió no pot ser futura.")]
    public void La_seccion_de_fechas_incluye_el_aviso_de_emision_futura_y_el_servidor_lo_traduce(string cultura, string aviso)
    {
        EnIdioma(cultura, () =>
        {
            var cut = Detalle(DocA);
            _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.EmisionFutura);
            PulsarValidar(cut);
            Confirmar(cut);
            Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(aviso);

            var emision = DiaDeNegocio.Hoy().AddDays(2);
            _mediador.Cola[1] = _mediador.Cola[1] with { FechaEmision = emision, FechaVencimiento = emision.AddYears(1) };
            var fechas = Detalle(DocB).Find("section[aria-labelledby=vd-fechas]");
            fechas.GetAttribute("aria-describedby").Should().Be("vd-fechas-original vd-ayuda-fechas vd-fecha-mala");
            fechas.QuerySelector("#vd-fecha-mala[role=alert]")!.TextContent.Should().Be(aviso);
        });
    }

    [Theory]
    [InlineData("Rechazar documento", "Datos erróneos", CausaRechazoEvidenciaInbound.DatosErroneos)]
    [InlineData("Marcar documento incompleto", "Falta un anexo", CausaRechazoEvidenciaInbound.Incompleto)]
    public async Task La_emision_futura_solo_impide_validar_y_llega_intacta_al_comando(string accion, string opcion, CausaRechazoEvidenciaInbound causa)
    {
        var emision = DiaDeNegocio.Hoy().AddDays(2);
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaEmision = emision, FechaVencimiento = emision.AddYears(1) };
        var cut = Detalle(DocA);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        cut.Find("#vd-fecha-mala").TextContent.Should().Be("La fecha de emisión no puede ser futura.");
        cut.Find("#vd-ayuda-fechas").TextContent.Should().Contain("«Rechazar»").And.Contain("«Marcar documento incompleto»");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeFalse();
        Pulsar(cut, accion);
        await Elegir(cut, opcion);
        EnPantalla(cut, () => cut.Find("textarea").Input("Revisa la fecha."));
        await PulsarYEsperar(cut, accion);

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        comando.Rechazo!.Causa.Should().Be(causa);
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(emision, emision.AddYears(1)));
    }

    [Fact]
    public async Task Sin_conclusion_no_se_valida_por_atajo_y_el_certificado_nunca_se_rechaza()
    {
        var fila = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[0] = fila;
        var cut = Detalle(DocA);
        var atajos = cut.FindComponent<AtajosValidacion>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("v"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await cut.InvokeAsync(() => atajos.RecibirAtajo("r"));
        cut.FindAll("#vd-explicacion-rechazo").Should().BeEmpty();
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("r"));
        cut.FindAll("#vd-explicacion-rechazo").Should().BeEmpty();

        var boton = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento");
        boton.GetAttribute("aria-describedby").Should().Be("vd-rechazo-no-disponible");
        var motivo = cut.Find("#vd-rechazo-no-disponible").TextContent;
        motivo.Should().Contain("No se puede rechazar un certificado de aptitud");
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var rechazo = await servicio.RechazarAsync(new SolicitudRechazar(Fila(DocA), "Documento ilegible", "No se lee.",
            fila.FechaEmision, fila.FechaVencimiento));
        rechazo.Should().Be(RespuestaValidacion<VeredictoRegistrado>.Rechazada(motivo));
        _mediador.Comandos.Should().BeEmpty();
        _mediador.Transcripciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, ConclusionAptitud.Apto, "No encontramos este documento entre tus pendientes.")]
    [InlineData(true, (ConclusionAptitud)99, "Selecciona la conclusión del certificado")]
    public async Task El_servicio_descarta_la_conclusion_que_no_corresponde_o_no_existe(
        bool soloConclusion, ConclusionAptitud conclusion, string mensaje)
    {
        var fila = _mediador.Cola[0] with { SoloConclusionAptitud = soloConclusion };
        _mediador.Cola[0] = fila;
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();

        var respuesta = await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), fila.FechaEmision,
            fila.FechaVencimiento, true, [], conclusion)
        { IdentidadVista = new(fila.Identificador) });

        respuesta.Should().Be(RespuestaValidacion<VeredictoRegistrado>.Rechazada(mensaje));
        _mediador.Comandos.Should().BeEmpty();
        _mediador.Transcripciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_falla_la_transcripcion_el_certificado_sigue_pendiente_sin_Deshacer_ni_arrastrar_la_conclusion(bool excepcion)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[1] = _mediador.Cola[1] with { SoloConclusionAptitud = true };
        if (excepcion)
            _mediador.Excepcion = new FluentValidation.ValidationException(
                [new FluentValidation.Results.ValidationFailure("Conclusion", "Conclusión no válida.")]);
        else
            _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.NoApto));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Transcripciones.Should().ContainSingle();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
        cut.Markup.Should().NotContain("Deshacer (");
        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("#vd-conclusion input[checked]").Should().BeEmpty();
    }

    [Fact]
    public void Validar_manda_el_veredicto_previo_y_ofrece_Deshacer_durante_su_ventana()
    {
        var cut = Detalle(DocA);

        Pulsar(cut, "Validar documento");
        // Sin lectura con IA la pantalla pide confirmarlo antes de registrar.
        _mediador.Comandos.Should().BeEmpty();
        Confirmar(cut);

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        (comando.ContratoAccesoId, comando.DocumentoOrigenId, comando.TipoDocumentoId, comando.Rechazo)
            .Should().Be((Contrato, DocA, TipoTce, (RechazoInicialEvidenciaInbound?)null));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)),
            "el Command solo registra el veredicto si el original conserva las fechas que vio el Gestor CAE");
        cut.Markup.Should().Contain("Deshacer (", "B-22: el veredicto queda 10 s en su ventana de Deshacer");
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Validar documento").Should().OnlyContain(b => b.HasAttribute("disabled"),
            "el documento ya tiene veredicto");
    }

    [Fact]
    public async Task Rechazar_exige_explicacion_y_manda_causa_y_motivo_literal()
    {
        var cut = Detalle(DocA);

        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        EnPantalla(cut, () => cut.Find("textarea").Input("   "));
        await PulsarYEsperar(cut, "Rechazar documento");
        _mediador.Comandos.Should().BeEmpty("sin explicación no sale ningún rechazo");

        await Elegir(cut, "Fuera de vigencia");
        EnPantalla(cut, () => cut.Find("textarea").Input("La fecha de emisión es de 2019."));
        await PulsarYEsperar(cut, "Rechazar documento");

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        comando.Rechazo.Should().Be(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.CaducadoAlPresentar, "La fecha de emisión es de 2019."));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)));
        cut.Markup.Should().Contain("Deshacer (");
    }

    [Theory]
    [InlineData("es-ES", "Marcar documento incompleto", "Elige qué falta en la lista.", "Incompleto registrado. Al aplicarse, vuelve a la Empresa contratista")]
    [InlineData("ca-ES", "Marcar el document com a incomplet", "Tria què falta a la llista.", "Incomplet registrat. Quan s'apliqui, torna a l'Empresa contractista")]
    public void Incompleto_empieza_sin_eleccion_y_Otro_no_se_anade_al_aviso(string cultura, string accion, string aviso, string mensaje)
    {
        EnIdioma(cultura, () =>
        {
            var cut = Detalle(DocA);
            Pulsar(cut, accion);
            var primera = cut.Find("select option:first-child");
            primera.GetAttribute("value").Should().BeEmpty();
            primera.HasAttribute("selected").Should().BeTrue();
            primera.TextContent.Should().Be(aviso);
            cut.Find("textarea").Input("Anexo II");
            Pulsar(cut, accion);

            _mediador.Comandos.Should().BeEmpty();
            Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(aviso);
            cut.Find("select").Change("Otro");
            Pulsar(cut, accion);

            _mediador.Comandos.Should().ContainSingle().Which.Rechazo!.Motivo.Should().Be("Anexo II");
            cut.Find(".avd-mensaje").TextContent.Should().Be(mensaje);
        });
    }

    [Fact]
    public void Cambiar_la_falta_recalcula_el_limite_sin_recortar_la_explicacion_y_Otro_la_guarda_sin_prefijo()
    {
        var cut = Detalle(DocA);
        Pulsar(cut, "Marcar documento incompleto");
        cut.Find("select").Change("Otro");
        var maximo = ServicioValidacionInboundConBackend.LongitudMaximaExplicacion;
        var explicacion = new string('a', maximo);
        cut.Find("#vd-explicacion-incompleto").Input(explicacion);
        cut.Find("#vd-limite-incompleto").TextContent.Trim().Should().Be($"{maximo} de {maximo} caracteres.");

        cut.Find("select").Change("Falta un anexo");
        var limite = maximo - "Falta un anexo. ".Length;
        cut.Find("#vd-limite-incompleto").TextContent.Should().Contain($"{maximo} de {limite} caracteres.")
            .And.Contain($"La explicación no puede superar {limite} caracteres.");
        Pulsar(cut, "Marcar documento incompleto");
        _mediador.Comandos.Should().BeEmpty();

        cut.Find("select").Change("Otro");
        Pulsar(cut, "Marcar documento incompleto");
        _mediador.Comandos.Should().ContainSingle().Which.Rechazo!.Motivo.Should().Be(explicacion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Marcar_incompleto_por_boton_o_atajo_envia_la_falta_la_explicacion_y_las_fechas_y_ofrece_Deshacer(bool porAtajo)
    {
        var cut = Detalle(DocA);
        async Task MarcarIncompleto()
        {
            if (porAtajo)
            {
                var atajos = cut.FindComponent<AtajosValidacion>().Instance;
                await cut.InvokeAsync(() => atajos.RecibirAtajo("i"));
            }
            else
                Pulsar(cut, "Marcar documento incompleto");
        }

        await MarcarIncompleto();
        _mediador.Comandos.Should().BeEmpty();
        EnPantalla(cut, () => cut.Find("select").Change("Falta un anexo"));
        EnPantalla(cut, () => cut.Find("textarea").Input("  El segundo.  "));
        await MarcarIncompleto();

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        comando.Rechazo.Should().Be(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. El segundo."));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)));
        comando.Lote.Should().BeNull();
        cut.Markup.Should().Contain("Incompleto registrado").And.Contain("Falta un anexo").And.Contain("Deshacer (");

        var operaciones = _mediador.Orden.ToArray();
        var aviso = cut.FindComponent<AvisoDeshacer>().Instance;
        await cut.InvokeAsync(() => aviso.OnVencido.InvokeAsync());
        cut.Find(".vd-acciones [role=status]").TextContent.Should().Contain("Decisión registrada");
        _mediador.Orden.Should().Equal(operaciones, "el vencimiento no materializa ni vuelve a consultar la cola");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Las_fechas_son_de_solo_lectura_y_la_ayuda_no_las_atribuye_al_original(bool soloConclusion)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = soloConclusion };
        var cut = Detalle(DocA);

        var fechas = cut.Find("section[aria-labelledby=vd-fechas]");
        fechas.GetAttribute("tabindex").Should().Be("0");
        fechas.GetAttribute("aria-describedby").Should().Be("vd-fechas-original vd-ayuda-fechas");
        fechas.QuerySelectorAll("input, select, button, textarea, [contenteditable]").Should().BeEmpty();
        cut.FindAll("#vd-fechas-original dt").Select(d => d.TextContent).Should().Equal("Emisión", "Vencimiento");
        cut.FindAll("#vd-fechas-original dd").Select(d => d.TextContent).Should().Equal("01/03/2026", "01/03/2027");
        cut.Find("#vd-ayuda-fechas").TextContent.Should().Be(soloConclusion
            ? "Son las fechas que constan en TALVEG. Compruébalas en el PDF; si no coinciden, no lo valides. Puedes devolverlo por las fechas salvo que indique «No apto»."
            : "Son las fechas que constan en TALVEG. Compruébalas en el PDF. Si son incorrectas, elige «Rechazar» o «Marcar documento incompleto» y explica el motivo.");
        var ayuda = cut.Find("#vd-ayuda-fechas").TextContent;
        if (soloConclusion)
            ayuda.Should().Contain("no lo valides").And.NotContain("Rechazar").And.NotContain("Marcar documento incompleto");
        else
            ayuda.Should().Contain("Rechazar").And.Contain("Marcar documento incompleto").And.Contain("explica el motivo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void La_ayuda_de_las_fechas_en_catalan_no_las_atribuye_al_original(bool soloConclusion) => EnIdioma("ca-ES", () =>
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = soloConclusion };

        Detalle(DocA).Find("#vd-ayuda-fechas").TextContent.Should().Be(soloConclusion
            ? "Són les dates que consten a TALVEG. Comprova-les al PDF; si no coincideixen, no el validis. Pots retornar-lo per les dates tret que indiqui «No apte»."
            : "Són les dates que consten a TALVEG. Comprova-les al PDF. Si són incorrectes, tria «Rebutjar» o «Marcar el document com a incomplet» i explica el motiu.");
    });

    [Theory]
    [InlineData("Validar documento")]
    [InlineData("Rechazar documento")]
    [InlineData("Marcar documento incompleto")]
    public async Task La_decision_conserva_la_emision_y_la_ausencia_de_vencimiento_del_original(string accion)
    {
        var emision = new DateOnly(2025, 11, 23);
        _mediador.Cola[0] = _mediador.Cola[0] with
        {
            FechaEmision = emision,
            FechaVencimiento = null,
            EstadoVigencia = EstadoVigenciaDocumento.SinConfirmar
        };
        var cut = Detalle(DocA);
        cut.FindAll("#vd-fechas-original dd").Select(d => d.TextContent).Should().Equal("23/11/2025", "Sin fecha indicada");
        Pulsar(cut, accion);
        if (accion == "Validar documento")
            Confirmar(cut);
        else
        {
            if (accion == "Marcar documento incompleto")
                EnPantalla(cut, () => cut.Find("select").Change("Falta la firma o el sello"));
            else
                await Elegir(cut, "Firma o sello ausente");
            EnPantalla(cut, () => cut.Find("textarea").Input("Falta la firma."));
            await PulsarYEsperar(cut, accion);
        }

        _mediador.Comandos.Should().ContainSingle().Which.FechasVistas.Should().Be(new FechasDocumentoVistas(emision, null));
    }

    [Fact]
    public async Task Si_las_fechas_vistas_difieren_de_la_cola_ninguna_decision_llega_al_comando()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var fila = _mediador.Cola[0];
        var id = Fila(DocA);
        var validar = await servicio.ValidarAsync(new SolicitudValidar(id, fila.FechaEmision.AddDays(-1), fila.FechaVencimiento, true, []) { IdentidadVista = new(fila.Identificador) });
        var rechazar = await servicio.RechazarAsync(new SolicitudRechazar(id, "Datos erróneos", "Revisa la fecha.", fila.FechaEmision, null));
        var incompleto = await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(id, "Falta un anexo", "El segundo.", fila.FechaEmision, null));

        foreach (var respuesta in new[] { validar, rechazar, incompleto })
        {
            respuesta.EsConflicto.Should().BeTrue();
            respuesta.Mensaje.Should().Contain("Vuelve a abrirlo");
        }
        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public void Un_rechazo_del_servidor_se_dice_y_el_documento_sigue_pendiente()
    {
        _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);
        var cut = Detalle(DocA);

        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Comandos.Should().ContainSingle();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse(
            "el veredicto no se registró: el documento sigue pendiente");
    }

    [Theory]
    [InlineData("es-ES", "otra persona o que el Centro se haya dado de baja.", "otra persona o el Centro se ha dado de baja.")]
    [InlineData("ca-ES", "una altra persona o el Centre s'ha donat de baixa.", "una altra persona o el Centre s'ha donat de baixa.")]
    public async Task Al_decidir_y_al_abrir_lo_que_ya_no_esta_en_la_cola_se_nombra_la_baja_del_Centro(string cultura, string alDecidir, string alAbrir)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
            await servicio.ObtenerColaAsync();
            var huella = await EntregarAsync(servicio, DocA);
            var fila = _mediador.Cola[0];
            _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.NoEncontrada);

            var respuesta = await servicio.RechazarAsync(
                new(Fila(DocA), "Otro", "Falta la firma.", fila.FechaEmision, fila.FechaVencimiento, huella));

            respuesta.Aceptada.Should().BeFalse();
            respuesta.Mensaje.Should().EndWith(alDecidir);

            // Deshacer relee la cola al reabrir el documento: si ya no está, esta es la pantalla que queda.
            _mediador.Cola.RemoveAt(0);
            Render<ValidacionDocumento>(p => p.Add(x => x.Id, Fila(DocA))).Markup.Replace("&#39;", "'").Should().Contain(alAbrir);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    /// <summary>
    /// D-12: la marca de la base (<c>SubidoPorQuienValida</c>) llega por el adaptador real hasta la pantalla: en esa fila
    /// solo Validar se deshabilita, y la otra fila de la cola sigue validable.
    /// </summary>
    [Fact]
    public void La_marca_de_D12_del_backend_deshabilita_Validar_solo_en_su_documento()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.AddRange([Pendiente(DocA, "Ana Pérez") with { SubidoPorQuienValida = true }, Pendiente(DocB, "Luis Gil")]);

        var propio = Detalle(DocA);
        propio.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeTrue();
        propio.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar documento").HasAttribute("disabled").Should().BeFalse();

        var ajeno = Detalle(DocB);
        ajeno.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    /// <summary>
    /// D-12: los dos bloqueos de Validar que decide el Command (lo subió quien valida; hay impersonación) se dicen con el
    /// texto de la pantalla en su idioma, no con el literal español del error.
    /// </summary>
    [Theory]
    [InlineData("EvidenciaInbound.ValidaLoQueSubio", "es-ES", "Lo subiste tú: lo valida otra persona.")]
    [InlineData("EvidenciaInbound.ValidaLoQueSubio", "ca-ES", "L'has pujat tu: el valida una altra persona.")]
    [InlineData("EvidenciaInbound.ValidarBajoImpersonacionNoDisponible", "es-ES",
        "Mientras actúas en nombre de otro usuario no se puede validar. Rechazar sigue disponible.")]
    [InlineData("EvidenciaInbound.ValidarBajoImpersonacionNoDisponible", "ca-ES",
        "Mentre actues en nom d'un altre usuari no es pot validar. Rebutjar continua disponible.")]
    public void Un_bloqueo_D12_del_servidor_se_dice_en_el_idioma_de_la_pantalla(string codigo, string cultura, string esperado)
    {
        var error = codigo == EvidenciaInboundErrores.ValidaLoQueSubio.Codigo
            ? EvidenciaInboundErrores.ValidaLoQueSubio
            : EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible;
        _mediador.Respuesta = Result.Fallo<Guid>(error);
        var culturaPrevia = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var cut = Detalle(DocA);

            PulsarValidar(cut);
            Confirmar(cut);

            _mediador.Comandos.Should().ContainSingle();
            Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(esperado);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culturaPrevia;
        }
    }

    [Fact]
    public void Bajo_impersonacion_el_certificado_no_ofrece_rechazar_en_el_mensaje_de_bloqueo()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Respuesta = Result.Fallo<Guid>(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, [1]);
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));

        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Transcripciones.Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje)
            .Should().Contain("Mientras actúas en nombre de otro usuario no se puede validar.");
    }

    [Fact]
    public async Task Una_validacion_del_Command_se_dice_en_la_pantalla_y_el_documento_sigue_pendiente()
    {
        _mediador.Excepcion = new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure("Rechazo.Motivo", "Indica el motivo del rechazo.")]);
        var cut = Detalle(DocA);

        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        cut.Find("#vd-explicacion-rechazo").GetAttribute("maxlength").Should().Be("1000", "el límite del motivo literal");
        EnPantalla(cut, () => cut.Find("textarea").Input("Falta la firma."));
        await PulsarYEsperar(cut, "Rechazar documento");

        _mediador.Comandos.Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje)
            .Should().Contain("Indica el motivo del rechazo.", "no cae al límite de errores de la página");
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la firma.", "se corrige y se vuelve a enviar");
        cut.FindAll(".vd-botones button").Single(b => b.TextContent.Trim() == "Rechazar documento").HasAttribute("disabled").Should().BeFalse();
        Pulsar(cut, "Cancelar rechazo");
        Pulsar(cut, "Descartar cambios");
        cut.FindAll(".vd-botones button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "No se pudo registrar la decisión sobre el documento. Vuelve a abrirlo y revisa su estado.")]
    [InlineData("ca-ES", "No s'ha pogut registrar la decisió sobre el document. Torna a obrir-lo i revisa'n l'estat.")]
    public void Tras_un_conflicto_la_pantalla_relee_el_documento_conserva_el_aviso_y_reintenta_con_las_fechas_nuevas(
        string cultura, string aviso)
    {
        EnIdioma(cultura, () =>
        {
            var cut = Detalle(DocA);
            var corregido = new DateOnly(2027, 6, 1);
            _mediador.Cola[0] = _mediador.Cola[0] with { FechaVencimiento = corregido };
            _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
            var visor = Direccion(cut);
            PulsarValidar(cut);
            Confirmar(cut);

            cut.FindAll("#vd-fechas-original dd").Last().TextContent.Should().Be("01/06/2027");
            Direccion(cut).Should().NotBe(visor, "el original puede haber cambiado: tras un conflicto se vuelve a pedir, y es otra apertura");
            Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(aviso);
            _mediador.Respuesta = Result.Exito(Guid.NewGuid());
            PulsarValidar(cut);
            Confirmar(cut);
            _mediador.Comandos.Select(c => c.FechasVistas.Vencimiento).Should().Equal(new DateOnly(2027, 3, 1), corregido);
        });
    }

    [Theory]
    [InlineData("Rechazar documento", "Datos erróneos")]
    [InlineData("Marcar documento incompleto", "Falta un anexo")]
    public async Task Si_el_documento_ya_no_admite_la_accion_el_conflicto_cierra_el_formulario(string accion, string opcion)
    {
        var cut = Detalle(DocA);
        Pulsar(cut, accion);
        await Elegir(cut, opcion);
        EnPantalla(cut, () => cut.Find("textarea").Input("Revisa la fecha."));
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        await PulsarYEsperar(cut, accion);

        cut.FindAll("#vd-conclusion").Should().ContainSingle();
        cut.FindAll("textarea").Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
    }

    [Theory]
    [InlineData("Rechazar documento", "Datos erróneos")]
    [InlineData("Marcar documento incompleto", "Falta un anexo")]
    public async Task Tras_un_conflicto_se_conserva_el_borrador_y_se_reintenta_con_las_fechas_nuevas(string accion, string opcion)
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Detalle(DocA);
        Pulsar(cut, accion);
        await Elegir(cut, opcion);
        EnPantalla(cut, () => cut.Find("textarea").Input("Revisa la segunda página."));
        // Elegir un motivo ya lleva el foco al texto; aquí cuenta el de después del conflicto.
        var focosAntes = accion == "Rechazar documento" ? 1 : 0;
        Focos().Should().HaveCount(focosAntes);
        var corregido = new DateOnly(2027, 6, 1);
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaVencimiento = corregido };
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        await PulsarYEsperar(cut, accion);

        Elegido(cut).Should().Be(opcion);
        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        Focos().Should().HaveCount(focosAntes + 1);
        Focos().Last().Should().Be(cut.Find("textarea").Id, "releer el documento quitó el campo en el que se escribía");
        _mediador.Respuesta = Result.Exito(Guid.NewGuid());
        await PulsarYEsperar(cut, accion);
        _mediador.Comandos.Select(c => c.FechasVistas.Vencimiento).Should().Equal(new DateOnly(2027, 3, 1), corregido);
        _mediador.Comandos.Last().Rechazo.Should().Be(_mediador.Comandos.First().Rechazo);

        string[] Focos() => modulo.Invocations.Where(i => i.Identifier == "enfocarAlFinal").Select(i => (string)i.Arguments[0]!).ToArray();
    }

    [Fact]
    public async Task Mientras_se_recupera_el_borrador_tras_un_conflicto_lo_que_se_teclea_no_pasa_de_documento()
    {
        var ids = PrepararEmpate(2);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var cut = Abrir(ids[0]);
        var antes = navegacion.Uri;
        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Datos erróneos");
        EnPantalla(cut, () => cut.Find("textarea").Input("Revisa la segunda página."));
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        var espera = _mediador.RetenerLectura();

        var decision = PulsarYEsperar(cut, "Rechazar documento");
        await _mediador.InicioLectura;
        try
        {
            await Teclear(cut, "j");
            navegacion.Uri.Should().Be(antes, "se perdería el texto escrito");
            cut.FindAll("button").Select(b => b.GetAttribute("aria-label")).Should().NotContain("Siguiente (J)", "no hay documento a la vista");
        }
        finally
        {
            espera.TrySetResult();
            await decision;
        }

        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        await Teclear(cut, "j");
        navegacion.Uri.Should().Be(antes, "el borrador recuperado se perdería sin preguntar");
        Pulsar(cut, "Salir y descartar");
        navegacion.Uri.Should().EndWith(ids[1].ToString(), "recuperado el borrador, los atajos vuelven");
    }

    [Theory]
    [InlineData("Rechazar documento", "vd-formulario-rechazo", "boton-destructivo")]
    [InlineData("Marcar documento incompleto", "vd-formulario-incompleto", "boton-primario")]
    public async Task Al_abrir_el_formulario_la_pantalla_va_a_el_y_enviarlo_es_la_unica_accion_principal(
        string accion, string formulario, string clase)
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Detalle(DocA);

        cut.FindAll(".vd-botones .boton-primario").Select(b => b.TextContent.Trim()).Should().Equal("Validar documento");
        await PulsarYEsperar(cut, accion);

        modulo.Invocations.Where(i => i.Identifier == "llevarAlFormulario").Select(i => i.Arguments[0]).Should().Equal(formulario);
        cut.Find("#" + formulario).GetAttribute("tabindex").Should().Be("-1", "sin él no puede recibir el foco");
        var principal = cut.FindAll(".vd-botones .boton-primario, .vd-botones .boton-destructivo").Should().ContainSingle().Subject;
        principal.TextContent.Trim().Should().Be(accion);
        principal.ClassList.Should().Contain(clase);
        cut.FindAll(".vd-botones .boton-primario").Should().HaveCount(clase == "boton-primario" ? 1 : 0);

        await PulsarYEsperar(cut, accion == "Rechazar documento" ? "Cancelar rechazo" : "Cancelar marca de incompleto");
        cut.FindAll(".vd-botones button").Select(b => b.TextContent.Trim()).Should().Contain("Validar documento");
        cut.FindAll(".vd-botones .boton-primario").Select(b => b.TextContent.Trim()).Should().Equal("Validar documento");
        modulo.Invocations.Count(i => i.Identifier == "llevarAlFormulario").Should().Be(1, "cancelar no abre nada");
    }

    [Fact]
    public async Task Al_descartar_lo_escrito_para_pasar_al_otro_formulario_la_pantalla_va_al_nuevo()
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        modulo.Mode = JSRuntimeMode.Loose;
        var cut = Detalle(DocA);
        await PulsarYEsperar(cut, "Marcar documento incompleto");
        cut.Find("textarea").Input("Falta la segunda hoja.");

        // El cambio directo de formulario se hace con el atajo, ya no hay un segundo botón de decisión.
        await Teclear(cut, "r");
        modulo.Invocations.Count(i => i.Identifier == "llevarAlFormulario").Should().Be(1, "aún se pregunta si se descarta");
        await PulsarYEsperar(cut, "Descartar cambios");

        modulo.Invocations.Where(i => i.Identifier == "llevarAlFormulario").Select(i => i.Arguments[0])
            .Should().Equal("vd-formulario-incompleto", "vd-formulario-rechazo");
    }

    [Theory]
    [InlineData("Rechazar documento", "Espacio")]
    [InlineData("Rechazar documento", "v")]
    [InlineData("Marcar documento incompleto", "Espacio")]
    [InlineData("Marcar documento incompleto", "v")]
    public async Task Los_atajos_de_validar_esperan_a_que_se_cierre_el_formulario(string accion, string tecla)
    {
        var cut = Detalle(DocA);
        await PulsarYEsperar(cut, accion);

        // El foco está en el formulario, no en un botón: la tecla llega como atajo.
        await Teclear(cut, tecla);
        _mediador.Comandos.Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll("textarea").Should().ContainSingle();

        await PulsarYEsperar(cut, accion == "Rechazar documento" ? "Cancelar rechazo" : "Cancelar marca de incompleto");
        await Teclear(cut, tecla);
        Confirmar(cut);
        _mediador.Comandos.Should().ContainSingle("con el formulario cerrado, valida como siempre").Which.Rechazo.Should().BeNull();
    }

    private static Task Teclear(IRenderedComponent<ValidacionDocumento> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo(tecla));

    /// <summary>Un rechazo que choca, con el borrador ya recuperado y el navegador sin contestar a la petición de foco.</summary>
    private async Task<(IRenderedComponent<ValidacionDocumento> Cut, JSRuntimeInvocationHandler Foco, Task Decision)>
        BorradorRecuperadoSinFoco(Guid id)
    {
        var modulo = JSInterop.SetupModule("./js/atajos-validacion-inbound.js");
        var cut = Abrir(id);
        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Datos erróneos");
        cut.Find("textarea").Input("Revisa la segunda página.");
        var pedido = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var foco = modulo.SetupVoid("enfocarAlFinal",
            i => pedido.TrySetResult(i.CancellationToken ?? CancellationToken.None) || pedido.Task.IsCompleted);
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));

        var decision = PulsarYEsperar(cut, "Rechazar documento");
        (await pedido.Task.WaitAsync(TimeSpan.FromSeconds(5))).CanBeCanceled.Should()
            .BeTrue("un navegador que no contesta no puede retener la pantalla");
        return (cut, foco, decision);
    }

    [Fact]
    public async Task Hasta_que_el_foco_vuelve_al_borrador_ni_se_pasa_de_documento_ni_se_repite_el_rechazo()
    {
        var ids = PrepararEmpate(2);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var antes = navegacion.Uri;
        var (cut, foco, decision) = await BorradorRecuperadoSinFoco(ids[0]);
        var tecla = Task.CompletedTask;
        try
        {
            var siguiente = cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Siguiente (J)"));
            siguiente.Instance.Deshabilitado.Should().BeTrue();
            await cut.InvokeAsync(() => siguiente.Instance.OnClick.InvokeAsync());
            navegacion.Uri.Should().Be(antes, "se perdería el texto escrito");
            // Sin esperarla: si se tomara por un atajo, no acabaría hasta que el navegador contestara.
            tecla = Teclear(cut, "r");
            _mediador.Comandos.Should().ContainSingle("la erre era del texto, no otro rechazo");
        }
        finally
        {
            foco.SetVoidResult();
            await Task.WhenAll(decision, tecla).WaitAsync(TimeSpan.FromSeconds(5));
        }

        cut.FindComponents<Boton>().Single(b => b.Markup.Contains("Siguiente (J)")).Instance.Deshabilitado.Should().BeFalse();
    }

    [Fact]
    public async Task Un_segundo_conflicto_sigue_protegido_cuando_acaba_de_recuperarse_el_primero()
    {
        var ids = PrepararEmpate(2);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var antes = navegacion.Uri;
        var (cut, foco, primera) = await BorradorRecuperadoSinFoco(ids[0]);
        var espera = _mediador.RetenerLectura();
        var segunda = PulsarYEsperar(cut, "Rechazar documento");
        await _mediador.InicioLectura;
        try
        {
            foco.SetVoidResult();
            await primera;
            await Teclear(cut, "j");
            navegacion.Uri.Should().Be(antes, "el segundo borrador aún no ha vuelto");
            await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/validacion/{ids[1]}"));
            navegacion.Uri.Should().Be(antes, "un enlace también lo perdería");
            Pulsar(cut, "Seguir editando");
        }
        finally
        {
            espera.TrySetResult();
            await segunda;
        }

        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
    }

    private async Task<IRenderedComponent<ValidacionDocumento>> FichaConBorrador(Guid[] ids, string accion = "Rechazar documento")
    {
        var cut = Abrir(ids[0]);
        await Preparar(cut, accion);
        return cut;
    }

    [Theory]
    [InlineData("Rechazar documento", "boton")]
    [InlineData("Rechazar documento", "atajo")]
    [InlineData("Rechazar documento", "selector")]
    [InlineData("Marcar documento incompleto", "boton")]
    public async Task Aviso_de_salida_al_cambiar_de_documento(string accion, string via)
    {
        var ids = PrepararEmpate(3);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var origen = navegacion.Uri;
        var cut = await FichaConBorrador(ids, accion);

        async Task Intentar()
        {
            if (via == "boton") Pulsar(cut, "Siguiente (J)");
            else if (via == "atajo") await Teclear(cut, "j");
            else
            {
                if (cut.FindAll(".vd-pendientes-panel").Count == 0) EnPantalla(cut, () => cut.Find(".vd-pendientes-boton").Click());
                EnPantalla(cut, () => cut.FindAll(".vd-pendientes-panel tbody a")[1].Click());
            }
        }

        await Intentar();
        navegacion.Uri.Should().Be(origen);
        Pulsar(cut, "Seguir editando");
        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");

        await Intentar();
        Pulsar(cut, "Salir y descartar");
        navegacion.Uri.Should().EndWith(ids[1].ToString());
        _mediador.Comandos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cambio_de_documento_sin_texto_propio(bool conFormularioAbierto)
    {
        var ids = PrepararEmpate(3);
        var cut = Abrir(ids[0]);
        if (conFormularioAbierto) Pulsar(cut, "Rechazar documento");
        Pulsar(cut, "Siguiente (J)");

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(ids[1].ToString());
    }

    [Fact]
    public async Task Aviso_de_salida_durante_la_relectura_tras_un_conflicto()
    {
        var ids = PrepararEmpate(3);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var origen = navegacion.Uri;
        var cut = await FichaConBorrador(ids);
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        var espera = _mediador.RetenerLectura();
        var envio = PulsarYEsperar(cut, "Rechazar documento");
        await _mediador.InicioLectura;
        try
        {
            await Teclear(cut, "Escape");
            await Teclear(cut, "j");
            navegacion.Uri.Should().Be(origen);
            // Los atajos no actúan mientras se relee; un enlace sí, y pregunta.
            await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/validacion/{ids[1]}"));
            navegacion.Uri.Should().Be(origen);
            Pulsar(cut, "Seguir editando");
        }
        finally
        {
            espera.TrySetResult();
            await envio;
        }

        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
    }

    [Theory]
    [InlineData("r")]
    [InlineData("i")]
    [InlineData("v")]
    [InlineData("Espacio")]
    [InlineData("j")]
    public async Task Atajos_con_el_selector_de_pendientes_abierto(string tecla)
    {
        var ids = PrepararEmpate(3);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var origen = navegacion.Uri;
        var cut = Abrir(ids[0]);
        cut.Find(".vd-pendientes-boton").Click();

        // Dos veces: Rechazar y Marcar documento incompleto confirman con la segunda.
        await Teclear(cut, tecla);
        await Teclear(cut, tecla);

        _mediador.Comandos.Should().BeEmpty();
        cut.FindAll("textarea").Should().BeEmpty();
        cut.FindComponent<DialogoConfirmacion>().Instance.Visible.Should().BeFalse();
        cut.FindAll(".vd-pendientes-panel").Should().ContainSingle();
        navegacion.Uri.Should().Be(origen);
    }

    [Fact]
    public async Task Escape_con_el_selector_de_pendientes_abierto()
    {
        var ids = PrepararEmpate(3);
        var cut = await FichaConBorrador(ids);
        EnPantalla(cut, () => cut.Find(".vd-pendientes-boton").Click());

        await Teclear(cut, "Escape");

        cut.FindAll(".vd-pendientes-panel").Should().BeEmpty();
        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        var focos = JSInterop.Invocations.Where(i => i.Identifier == "Blazor._internal.domWrapper.focus").Select(i => i.Arguments[0]).ToArray();
        focos.Should().HaveCount(2, "al abrir va al buscador y al cerrar vuelve al botón").And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Escape_de_un_dialogo_modal_en_la_ficha()
    {
        var ids = PrepararEmpate(3);
        var cut = await FichaConBorrador(ids);
        await Teclear(cut, "j");

        await Teclear(cut, "EscapeEnDialogo");

        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        cut.Markup.Should().NotContain("¿Descartar cambios?", "el diálogo abierto es el de salir");
    }

    [Fact]
    public async Task Cancelar_mientras_se_envia_no_deja_la_pregunta_sobre_un_documento_decidido()
    {
        var cut = Detalle(DocA);
        await Preparar(cut, "Rechazar documento");
        _mediador.RegistroAsincrono = true;
        _mediador.AlRegistrar = () => _ = Teclear(cut, "Escape");

        await Enviar(cut, "Rechazar documento");

        cut.FindComponents<ConfirmarDescartarCambios>().Should().BeEmpty();
        _mediador.Comandos.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_conflicto_al_guardar_no_atribuye_el_cambio_al_original()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        var fila = _mediador.Cola[0];
        _mediador.Respuesta = Result.Fallo<Guid>(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto al guardar."));

        var respuesta = await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, [], HuellaVista: huella) { IdentidadVista = new(fila.Identificador) });

        respuesta.Mensaje.Should().Be("No se pudo registrar la decisión sobre el documento. Vuelve a abrirlo y revisa su estado.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_conflicto_de_fechas_se_dice_y_la_fila_se_relee_con_las_del_original(bool incompleto)
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        var vencimientoCorregido = new DateOnly(2027, 6, 1);
        var corregido = Pendiente(DocA, "Ana Pérez") with { FechaVencimiento = vencimientoCorregido };
        _mediador.Cola[_mediador.Cola.FindIndex(p => p.DocumentoOrigenId == DocA)] = corregido;

        var veredicto = incompleto
            ? await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(Fila(DocA), "Falta un anexo", "El segundo.",
                new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1), huella))
            : await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), new DateOnly(2026, 3, 1),
                new DateOnly(2027, 3, 1), ConfirmadoConErrores: false, DestinosAdicionales: [], HuellaVista: huella)
            { IdentidadVista = new("12345678Z") });

        veredicto.Valor.Should().BeNull("el veredicto no se registró");
        veredicto.Mensaje.Should().Contain("Vuelve a abrirlo");
        var documento = await servicio.ObtenerDocumentoAsync(Fila(DocA));
        documento.Valor!.Vencimiento.Should().Be(vencimientoCorregido,
            "la ficha vuelve a leer el original en vez de seguir mostrando el vencimiento anterior");
    }

    [Theory]
    [InlineData("Firmado por el servicio de prevención.", false)]
    [InlineData(null, true)]
    public async Task El_documento_abierto_lleva_el_criterio_de_su_requerimiento(string? texto, bool sinEscribir)
    {
        _mediador.Criterio = () => new(texto);
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        _mediador.CriteriosPedidos.Should().BeEmpty("la cola no lee criterios");

        var documento = await servicio.ObtenerDocumentoAsync(Fila(DocA));

        documento.Valor!.Criterio.Texto.Should().Be(texto ?? string.Empty);
        documento.Valor.Criterio.SinEscribir.Should().Be(sinEscribir);
        var fila = _mediador.Cola.Single(p => p.DocumentoOrigenId == DocA);
        _mediador.CriteriosPedidos.Should().ContainSingle().Which.Should().Be(
            new ObtenerCriterioAceptacionInboundQuery(fila.ContratoAccesoId, fila.TipoDocumentoId!.Value, fila.TrabajadorId));
    }

    [Fact]
    public async Task Si_el_criterio_no_se_puede_leer_el_documento_se_abre_igual()
    {
        _mediador.Criterio = () => throw new InvalidOperationException("sin base de datos");

        var documento = await Services.GetRequiredService<IServicioValidacionInbound>().ObtenerDocumentoAsync(Fila(DocA));

        documento.Valor!.Criterio.Texto.Should().BeEmpty();
        documento.Valor.Criterio.SinEscribir.Should().BeFalse("no se sabe si está escrito");
        _mediador.CriteriosPedidos.Should().ContainSingle("control: se intentó leer");
    }

    [Fact]
    public void Un_tipo_que_el_catalogo_del_Tenant_TCE_no_tiene_no_llega_al_backend()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez", tipo: Guid.Empty) with { TipoDocumentoId = null });
        var cut = Detalle(DocA);

        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_resuelto_deja_la_cola()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        var cola = await servicio.ObtenerColaAsync();

        // La prueba no quita la fila: el mediador falso solo la deja de listar porque la pantalla registró el veredicto de ese
        // par, como hace ObtenerColaValidacionInboundQuery con un veredicto en ventana (VeredictosInboundTests).
        _mediador.Comandos.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(DocA);
        _mediador.Cola.Should().Contain(p => p.DocumentoOrigenId == DocA, "control: el original sigue en el otro Tenant");
        cola.Valor!.Documentos.Select(d => d.Titular).Should().Equal("Luis Gil");
    }

    [Fact]
    public async Task Un_veredicto_deshecho_devuelve_el_documento_a_la_cola()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var huella = await EntregarAsync(servicio, DocA);
        var registrado = await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), new DateOnly(2026, 3, 1),
            new DateOnly(2027, 3, 1), ConfirmadoConErrores: false, DestinosAdicionales: [], HuellaVista: huella)
        { IdentidadVista = new("12345678Z") });

        await servicio.DeshacerAsync(registrado.Valor!.VeredictoId);
        var cola = await servicio.ObtenerColaAsync();

        cola.Valor!.Documentos.Select(d => d.Titular).Should().Contain("Ana Pérez");
    }

    [Fact]
    public async Task Leer_la_cola_aplica_antes_los_veredictos_vencidos_de_quien_la_lee()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();

        await servicio.ObtenerColaAsync();

        _mediador.Orden.Should().Equal("Materializar", "Cola");
    }

    [Fact]
    public async Task Deshacer_manda_el_Command_con_el_veredicto_y_dice_el_rechazo_del_servidor()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var veredicto = Guid.NewGuid();

        var aceptado = await servicio.DeshacerAsync(veredicto);
        _mediador.RespuestaDeshacer = Result.Fallo(VeredictoInboundErrores.PlazoPasado);
        var tarde = await servicio.DeshacerAsync(veredicto);

        _mediador.Deshechos.Select(d => d.VeredictoId).Should().Equal(veredicto, veredicto);
        aceptado.Aceptada.Should().BeTrue();
        tarde.Aceptada.Should().BeFalse();
        tarde.Mensaje.Should().Be(VeredictoInboundErrores.PlazoPasado.Mensaje);
    }

    private static readonly TimeSpan PasadoElPlazo = TimeSpan.FromSeconds(11);

    private IEnumerable<string> Avisos => Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje);

    private static Task DeshacerAviso(IRenderedComponent<ValidacionDocumento> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim().StartsWith("Deshacer", StringComparison.Ordinal)).ClickAsync(new());

    [Theory]
    [InlineData(EstadoVeredictoInbound.Materializado, false, "La decisión ya está aplicada.")]
    [InlineData(EstadoVeredictoInbound.EnVentana, false, "La decisión todavía no se ha aplicado.")]
    [InlineData(EstadoVeredictoInbound.Descartado, false, "La decisión no se ha aplicado porque algo ha cambiado desde que revisaste el documento.")]
    [InlineData(EstadoVeredictoInbound.Materializado, true, "No se ha podido comprobar si la decisión se ha aplicado.")]
    public async Task Al_vencer_el_plazo_se_aplica_la_decision_y_se_dice_en_que_quedo_segun_el_servidor(
        EstadoVeredictoInbound destino, bool revocado, string texto)
    {
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(10)));
        _mediador.Pedidos.Should().BeEmpty("el plazo de Deshacer no se acorta");

        // La revocación llega durante el plazo: ni se aplica ni se da por aplicada.
        _mediador.Destino = destino;
        _mediador.Revocado = revocado;
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(1)));

        await cut.WaitForAssertionAsync(() => cut.Find(".vd-acciones [role=status]").TextContent.Should().Contain(texto));
        var veredicto = _mediador.Pedidos.Should().ContainSingle().Subject;
        _mediador.Estados[veredicto].Should().Be(revocado ? EstadoVeredictoInbound.EnVentana : destino);
        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
        cut.FindAll(".vd-botones button").Should().OnlyContain(b => b.HasAttribute("disabled"));
    }

    [Fact]
    public async Task Deshacer_B_no_cancela_el_plazo_de_A_que_se_aplica_y_se_dice_con_su_nombre()
    {
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.Comandos.Should().HaveCount(2);
        var (a, b) = (_mediador.Registrados[0], _mediador.Registrados[1]);

        await cut.FindAll(".avd button")[1].ClickAsync(new());
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));

        await cut.WaitForAssertionAsync(() => Avisos.Should().ContainSingle(m => m.StartsWith("Ana Pérez") && m.EndsWith("La decisión ya está aplicada.")));
        _mediador.Estados[a].Should().Be(EstadoVeredictoInbound.Materializado);
        _mediador.Estados[b].Should().Be(EstadoVeredictoInbound.Deshecho);
        _mediador.Pedidos.Should().Equal(a);
        Avisos.Should().NotContain(m => m.StartsWith("Luis Gil"));
    }

    [Fact]
    public void El_mismo_original_en_dos_contratos_del_mismo_centro_identifica_cada_deshacer()
    {
        var otro = Guid.Parse("00000000-0000-0000-0000-0000000000c2");
        _mediador.VeredictosDistintos = true;
        _mediador.Cola[1] = _mediador.Cola[0] with { ContratoAccesoId = otro };
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        cut.Render(p => p.Add(x => x.Id, ServicioValidacionInboundConBackend.IdDeFila(otro, DocA)));
        EnPantalla(cut, () => _aperturas.Terminar(Usuario, Apertura(cut), otro, DocA,
            _aperturas.Empezar(Usuario, Apertura(cut), otro, DocA, [1])));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        var titulos = cut.FindAll(".avd button").Select(b => cut.Find("#" + b.GetAttribute("aria-describedby")).TextContent).ToArray();
        titulos.Should().HaveCount(2);
        titulos[0].Should().Contain("Planta Zaragoza Norte").And.Contain("000000c1");
        titulos[1].Should().Contain("Planta Zaragoza Norte").And.Contain("000000c2");
    }

    [Fact]
    public async Task Si_el_alta_llega_despues_del_margen_se_comprueba_sin_abrir_otro_plazo()
    {
        var cut = Detalle(DocA);
        _mediador.Latencia = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(2);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        var id = _mediador.Registrados.Should().ContainSingle().Subject;
        await cut.WaitForAssertionAsync(() => _mediador.Pedidos.Should().Equal(id));
        await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().BeEmpty());
        _mediador.Estados[id].Should().Be(EstadoVeredictoInbound.Materializado);
    }

    [Fact]
    public async Task Cada_aviso_descuenta_su_latencia_y_la_aplicacion_respeta_el_vencimiento_original()
    {
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        _mediador.Latencia = TimeSpan.FromMilliseconds(3500);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        cut.Find(".avd button").TextContent.Trim().Should().Be("Deshacer (7 s)");

        Abrir(Fila(DocB), cut);
        _mediador.Latencia = TimeSpan.FromMilliseconds(1500);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.WaitForAssertionAsync(() => cut.FindAll(".avd button").Select(b => b.TextContent.Trim())
            .Should().Equal("Deshacer (5 s)", "Deshacer (9 s)"));

        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(6)));
        await cut.WaitForAssertionAsync(() => _mediador.Pedidos.Should().Equal(_mediador.Registrados[0]));
        await cut.WaitForAssertionAsync(() => cut.FindAll(".avd button").Select(b => b.TextContent.Trim())
            .Should().Equal("Deshacer (3 s)"));
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMilliseconds(3500)));
        await cut.WaitForAssertionAsync(() => _mediador.Pedidos.Should().Equal(_mediador.Registrados));
    }

    [Fact]
    public async Task Con_varias_decisiones_en_plazo_cada_aviso_deshace_la_de_su_documento_y_la_otra_se_aplica_a_su_hora()
    {
        // Mutante: guardar solo la última decisión. El aviso de A desaparecía al decidir B y «Deshacer» no decía de qué documento era.
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(4)));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var (a, b) = (_mediador.Registrados[0], _mediador.Registrados[1]);
        cut.FindAll(".avd-titulo").Select(t => t.TextContent.Split(" · ")[0]).Should().Equal("Ana Pérez", "Luis Gil");
        var botones = cut.FindAll(".avd button");
        botones.Select(boton => cut.Find("#" + boton.GetAttribute("aria-describedby")).TextContent.Split(" · ")[0])
            .Should().Equal(["Ana Pérez", "Luis Gil"], "con dos botones iguales, el nombre dice cuál es cuál");

        await botones[0].ClickAsync(new());

        _mediador.Deshechos.Should().ContainSingle().Which.VeredictoId.Should().Be(a);
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith(Fila(DocA).ToString());
        cut.Find(".avd-titulo").TextContent.Should().StartWith("Luis Gil");

        // A los 11 s de A, y no de B, no se aplica nada; a los de B, solo la suya.
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(7)));
        _mediador.Pedidos.Should().BeEmpty();
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(4)));
        await cut.WaitForAssertionAsync(() => _mediador.Pedidos.Should().Equal(b));
        _mediador.Estados[a].Should().Be(EstadoVeredictoInbound.Deshecho);
        _mediador.Estados[b].Should().Be(EstadoVeredictoInbound.Materializado);
        await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().BeEmpty());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_irse_el_primer_aviso_sigue_el_segundo_y_no_recibe_el_clic_que_iba_al_que_se_ha_ido(bool vence)
    {
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var (a, b) = (_mediador.Registrados[0], _mediador.Registrados[1]);

        if (vence) await cut.InvokeAsync(() => cut.FindComponents<AvisoDeshacer>()[0].Instance.OnVencido.InvokeAsync());
        else await cut.FindAll(".avd button")[0].ClickAsync(new());

        cut.FindAll(".avd-titulo").Should().ContainSingle().Which.TextContent.Should().StartWith("Luis Gil");
        Guid[] antes = vence ? [] : [a];
        await cut.Find(".avd button").ClickAsync(new());
        _mediador.Deshechos.Select(d => d.VeredictoId).Should().Equal(antes, "ese clic iba al aviso que se acaba de ir");

        // El botón no se queda gastado: en cuanto pasa la espera, deshace la suya.
        await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMilliseconds(600)));
        await cut.Find(".avd button").ClickAsync(new());
        _mediador.Deshechos.Select(d => d.VeredictoId).Should().Equal([.. antes, b]);
        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
    }

    [Fact]
    public async Task Al_irse_el_ultimo_aviso_los_de_arriba_no_se_mueven_y_se_pueden_pulsar_en_el_acto()
    {
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);

        await cut.FindAll(".avd button")[1].ClickAsync(new());
        await cut.Find(".avd button").ClickAsync(new());

        _mediador.Deshechos.Select(d => d.VeredictoId).Should().Equal(_mediador.Registrados[1], _mediador.Registrados[0]);
    }

    [Fact]
    public async Task Al_vencer_el_aviso_de_otra_decision_el_documento_decidido_sigue_diciendo_que_esta_registrado()
    {
        _mediador.VeredictosDistintos = true;
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var avisos = cut.FindComponents<AvisoDeshacer>().Select(a => a.Instance).ToList();

        await cut.InvokeAsync(() => avisos[1].OnVencido.InvokeAsync());
        await cut.InvokeAsync(() => avisos[0].OnVencido.InvokeAsync());

        cut.FindComponents<AvisoDeshacer>().Should().BeEmpty();
        cut.Find(".vd-acciones [role=status]").TextContent.Should().Contain("Decisión registrada");
    }

    [Theory]
    [InlineData(EstadoVeredictoInbound.Materializado)]
    [InlineData(EstadoVeredictoInbound.EnVentana)]
    public async Task Comprobada_la_decision_si_el_documento_vuelve_a_la_cola_se_ofrece_otra_vez(EstadoVeredictoInbound destino)
    {
        _mediador.Destino = destino;
        // La pantalla dura toda la sesión de trabajo: lo que ya se aplicó no se queda apartado para siempre.
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));
        await cut.WaitForAssertionAsync(() => Avisos.Should().ContainSingle(m => m.StartsWith("Ana Pérez")));
        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.Find(".vd-pendientes-panel").TextContent.Should().NotContain("Ana Pérez");

        _mediador.Revalidar(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));

        Abrir(Fila(DocA), cut);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
        cut.Find(".cabecera-listado-contador").TextContent.Should().Contain("1");
    }

    [Fact]
    public async Task Un_certificado_ya_registrado_se_ofrece_otra_vez_si_la_cola_lo_trae_y_no_deja_abierta_la_ayuda()
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        var cut = Detalle(DocA);
        SimularVisualizacion(cut, "%PDF certificado"u8.ToArray());
        ElegirConclusion(cut, nameof(ConclusionAptitud.Apto));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.Transcripciones.Should().ContainSingle();
        await cut.InvokeAsync(() => cut.FindComponent<AtajosValidacion>().Instance.RecibirAtajo("?"));
        cut.FindAll("[role=dialog]").Should().NotBeEmpty("control: la ayuda está abierta");

        // La cola que se lee al pasar a B sigue trayendo el certificado: hay que revalidarlo.
        Abrir(Fila(DocB), cut);

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.Find(".vd-pendientes-panel").TextContent.Should().Contain("Ana Pérez");
    }

    [Fact]
    public async Task Deshacer_con_el_paso_al_siguiente_ya_pedido_vuelve_al_documento_de_la_decision()
    {
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        navegacion.Uri.Should().EndWith(Fila(DocB).ToString());

        // La dirección ya es la de B, pero la pantalla todavía no ha recibido el cambio.
        await DeshacerAviso(cut);

        navegacion.Uri.Should().EndWith(Fila(DocA).ToString());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deshacer_con_otro_documento_ya_pedido_acaba_en_el_de_la_ultima_decision_deshecha(bool porDeshacer)
    {
        // El paso se ha pedido con «Siguiente», o deshaciendo la decisión de A mientras se ve B.
        _mediador.VeredictosDistintos = true;
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var cut = Abrir(Fila(DocA));
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var esperado = DocA;
        if (porDeshacer)
        {
            Abrir(Fila(DocB), cut);
            Pulsar(cut, "Validar documento");
            Confirmar(cut);
            await cut.FindAll(".avd button")[0].ClickAsync(new());
            navegacion.Uri.Should().EndWith(Fila(DocA).ToString());
            esperado = DocB;
            // El aviso de B acaba de subir al sitio del de A: antes de esto, el clic no se atiende.
            await cut.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMilliseconds(600)));
        }
        else
        {
            Pulsar(cut, "Siguiente (J)");
            navegacion.Uri.Should().EndWith(Fila(DocB).ToString());
        }

        await DeshacerAviso(cut);

        navegacion.Uri.Should().EndWith(Fila(esperado).ToString());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Ir_y_volver_con_la_decision_en_vuelo_no_deja_la_ficha_cargando()
    {
        // Mutante: comparar solo el Id. La respuesta cancelaba la carga de la ficha a la que se había vuelto.
        _mediador.RegistroAsincrono = true;
        var cut = Abrir(Fila(DocA));
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        TaskCompletionSource? espera = null;
        Task carga = Task.CompletedTask;
        _mediador.AlRegistrar = () =>
        {
            cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
            espera = _mediador.RetenerLectura();
            carga = cut.InvokeAsync(() => cut.Instance.SetParametersAsync(Microsoft.AspNetCore.Components.ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(ValidacionDocumento.Id)] = Fila(DocA) })));
        };
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.WaitForAssertionAsync(() => _mediador.Registrados.Should().ContainSingle());
        await cut.WaitForAssertionAsync(() => cut.FindComponents<AvisoDeshacer>().Should().ContainSingle());
        _mediador.Espera = null;
        espera!.TrySetResult();
        await carga;

        await cut.WaitForAssertionAsync(() => cut.FindComponents<EstadoCargando>().Should().BeEmpty());
    }

    [Fact]
    public async Task Un_Deshacer_rechazado_por_plazo_vencido_comprueba_en_que_quedo_la_decision()
    {
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.RespuestaDeshacer = Result.Fallo(VeredictoInboundErrores.PlazoPasado);
        _mediador.Vencer();

        await DeshacerAviso(cut);

        cut.Find(".vd-acciones [role=status]").TextContent.Should().Contain("La decisión ya está aplicada.");
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));
        _mediador.Pedidos.Should().ContainSingle("el rechazo ya lo comprobó");
    }

    [Theory]
    [InlineData(true, "La decisión ya está aplicada.")]
    [InlineData(false, "La decisión todavía no se ha aplicado.")]
    public async Task Si_Deshacer_lanza_se_comprueba_en_que_quedo_la_decision(bool vencido, string texto)
    {
        // Mutantes: dejar escapar la excepción, que nadie decía en qué quedaba, o dar el fallo por plazo vencido.
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        _mediador.FallaAlDeshacer = true;
        if (vencido)
            _mediador.Vencer();

        await DeshacerAviso(cut);

        cut.Find(".vd-acciones [role=status]").TextContent.Should().Contain(texto);
        Avisos.Should().Equal("No se ha podido confirmar si la decisión se ha deshecho.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_vencer_el_plazo_de_A_la_cola_se_relee_y_el_borrador_de_B_sigue(bool otroResolvioB)
    {
        _mediador.Cola.Add(Pendiente(Guid.NewGuid(), "Eva Sanz"));
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        Pulsar(cut, "Rechazar documento");
        await Elegir(cut, "Firma o sello ausente");
        EnPantalla(cut, () => cut.Find("textarea").Input("Falta la firma"));
        var lecturas = _mediador.Consultas;
        _mediador.Cola.RemoveAll(p => p.Titular == "Eva Sanz" || (otroResolvioB && p.DocumentoOrigenId == DocB));

        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));

        await cut.WaitForAssertionAsync(() => _mediador.Consultas.Should().Be(lecturas + 1));
        await cut.InvokeAsync(() => { });
        cut.Find("textarea").GetAttribute("value").Should().Be("Falta la firma");
        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.Find(".vd-pendientes-panel").TextContent.Should().NotContain("Eva Sanz", "la cola leída sustituye a la de pantalla");
    }

    [Fact]
    public async Task Una_decision_descartada_devuelve_el_documento_a_la_cola_de_la_pantalla()
    {
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        Abrir(Fila(DocB), cut);
        await cut.Find(".vd-pendientes-boton").ClickAsync(new());
        cut.Find(".vd-pendientes-panel").TextContent.Should().NotContain("Ana Pérez");
        _mediador.Destino = EstadoVeredictoInbound.Descartado;

        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));

        await cut.WaitForAssertionAsync(() => cut.Find(".vd-pendientes-panel").TextContent.Should().Contain("Ana Pérez"));
        Avisos.Should().ContainSingle(m => m.StartsWith("Ana Pérez") && m.Contains("no se ha aplicado"));
    }

    [Fact]
    public async Task Con_una_lectura_en_curso_la_cola_se_relee_al_terminar_sin_cancelarla()
    {
        var cut = Abrir(Fila(DocA));
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        var espera = _mediador.RetenerLectura();
        var destino = Microsoft.AspNetCore.Components.ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(ValidacionDocumento.Id)] = Fila(DocB) });
        var carga = cut.InvokeAsync(() => cut.Instance.SetParametersAsync(destino));
        var lectura = await _mediador.InicioLectura;
        await cut.InvokeAsync(() => _reloj.Avanzar(PasadoElPlazo));
        _mediador.Pedidos.Should().BeEmpty("espera a que la lectura libere el contexto");
        var lecturas = _mediador.Consultas;
        _mediador.Espera = null;
        espera.SetResult();
        await carga;

        await cut.WaitForAssertionAsync(() => Avisos.Should().ContainSingle(m => m.EndsWith("La decisión ya está aplicada.")));
        await cut.WaitForAssertionAsync(() => _mediador.Consultas.Should().Be(lecturas + 1));
        lectura.IsCancellationRequested.Should().BeFalse();
        SimularVisualizacion(cut, [1], DocB);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Cerrada_la_pantalla_antes_del_plazo_no_pide_nada_y_se_aplica_en_la_siguiente_lectura()
    {
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar documento");
        Confirmar(cut);
        await cut.InvokeAsync(cut.Instance.Dispose);
        _reloj.Avanzar(PasadoElPlazo);
        _mediador.Pedidos.Should().BeEmpty();

        await Services.GetRequiredService<IServicioValidacionInbound>().ObtenerColaAsync();

        _mediador.Estados.Values.Should().Equal(EstadoVeredictoInbound.Materializado);
    }

    private sealed class MediadorFalso(RelojConPlazos reloj) : IMediator
    {
        // Los veredictos registrados, con su estado: los vencidos se aplican de verdad al pedirlo, como en el servidor.
        public Dictionary<Guid, EstadoVeredictoInbound> Estados { get; } = [];
        public List<Guid> Registrados { get; } = [];
        private readonly Dictionary<Guid, DateTimeOffset> _vencen = [];

        /// <summary>Los identificadores con los que se pidió aplicar un veredicto concreto.</summary>
        public List<Guid> Pedidos { get; } = [];
        public EstadoVeredictoInbound Destino { get; set; } = EstadoVeredictoInbound.Materializado;
        public bool Revocado { get; set; }
        public TimeSpan Latencia { get; set; }
        public bool VeredictosDistintos { get; set; }
        public bool FallaAlDeshacer { get; set; }

        /// <summary>El reloj del servidor da por vencidos los plazos sin que haya corrido el de la pantalla.</summary>
        public void Vencer()
        {
            foreach (var id in _vencen.Keys) _vencen[id] = DateTimeOffset.MinValue;
        }

        public List<DocumentoPendienteInboundDto> Cola { get; } = [];
        public List<RegistrarVeredictoInboundCommand> Comandos { get; } = [];
        public List<RegistrarEvidenciaInboundCommand> Transcripciones { get; } = [];
        public List<DeshacerVeredictoInboundCommand> Deshechos { get; } = [];
        public List<ObtenerCriterioAceptacionInboundQuery> CriteriosPedidos { get; } = [];
        public Func<CriterioAceptacionInboundDto?> Criterio { get; set; } = () => null;
        public List<string> Orden { get; } = [];
        public Result RespuestaDeshacer { get; set; } = Result.Exito();
        public int Consultas { get; private set; }
        private TaskCompletionSource<CancellationToken>? _inicio;
        public Task<CancellationToken> InicioLectura => _inicio!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        public TaskCompletionSource? Espera { get; set; }
        public TaskCompletionSource? EsperaDeshacer { get; set; }
        public bool RegistroAsincrono { get; set; }

        /// <summary>Lo que pasa mientras el veredicto está en vuelo.</summary>
        public Action? AlRegistrar { get; set; }
        private CancellationToken _lecturaRetenida;
        private bool _retenerInclusoSiSeCancela;
        private readonly TaskCompletionSource<bool> _lecturaCanceladaAlDeshacer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> LecturaCanceladaAlDeshacer => _lecturaCanceladaAlDeshacer.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public TaskCompletionSource RetenerLectura(bool inclusoSiSeCancela = false)
        {
            _retenerInclusoSiSeCancela = inclusoSiSeCancela;
            _inicio = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // Los pares con un veredicto registrado y no deshecho, por veredicto: la consulta real no los lista mientras el
        // veredicto está en ventana.
        private readonly Dictionary<Guid, (Guid Contrato, Guid Documento)> _enVentana = [];

        /// <summary>El mismo documento, ya decidido, vuelve a la cola: hay que revalidarlo.</summary>
        public void Revalidar(Guid documento)
        {
            foreach (var id in _enVentana.Where(v => v.Value.Documento == documento).Select(v => v.Key).ToList()) _enVentana.Remove(id);
        }

        private List<DocumentoPendienteInboundDto> Consultar()
        {
            Consultas++;
            Orden.Add("Cola");
            if (Revocado) return [];
            return Cola.Where(p => !_enVentana.ContainsValue((p.ContratoAccesoId, p.DocumentoOrigenId))).ToList();
        }
        public Result<Guid> Respuesta { get; set; } = Result.Exito(Guid.NewGuid());

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerCriterioAceptacionInboundQuery criterio)
            {
                CriteriosPedidos.Add(criterio);
                return (TResponse)(object?)Criterio()!;
            }
            if (request is ObtenerEstadoVeredictoInboundQuery estado)
                return (TResponse)(object?)(!Revocado && Estados.TryGetValue(estado.VeredictoId, out var actual)
                    ? actual : (EstadoVeredictoInbound?)null)!;
            if (request is CerrarVeredictoInboundCommand cerrar && FalloAlCerrar is { } falloAlCerrar)
            {
                Cerrados.Add(cerrar.VeredictoId);
                throw falloAlCerrar;
            }
            object respuesta = request switch
            {
                ObtenerVeredictosSinAplicarInboundQuery sinAplicar => LeerSinAplicar(sinAplicar.Tramos),
                CerrarVeredictoInboundCommand cierre => Cerrar(cierre),
                MaterializarVeredictosInboundCommand materializar => Materializar(materializar),
                ObtenerColaValidacionInboundQuery => Consultar(),
                RegistrarVeredictoInboundCommand comando => Registrar(comando),
                RegistrarEvidenciaInboundCommand transcripcion => Transcribir(transcripcion),
                DeshacerVeredictoInboundCommand deshacer => Deshacer(deshacer),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            if (request is RegistrarVeredictoInboundCommand && RegistroAsincrono)
                await Task.Yield();
            if (request is DeshacerVeredictoInboundCommand && EsperaDeshacer is { } deshacerRetenido)
                await deshacerRetenido.Task;
            if (request is ObtenerColaValidacionInboundQuery && Espera is { } espera)
            {
                _lecturaRetenida = cancellationToken;
                _inicio!.SetResult(cancellationToken);
                await espera.Task.WaitAsync(_retenerInclusoSiSeCancela ? CancellationToken.None : cancellationToken);
            }
            return (TResponse)respuesta;
        }

        public List<VeredictoSinAplicarInboundDto> SinAplicar { get; } = [];
        public int? TotalSinAplicar { get; set; }
        public Exception? FalloSinAplicar { get; set; }
        public int LecturasSinAplicar { get; private set; }
        public List<Guid> Cerrados { get; } = [];
        public Exception? FalloAlCerrar { get; set; }
        public Result<CierreVeredictoInbound> RespuestaAlCerrar { get; set; } = Result.Exito(CierreVeredictoInbound.Cerrado);

        private VeredictosSinAplicarInboundDto LeerSinAplicar(int tramos)
        {
            LecturasSinAplicar++;
            return FalloSinAplicar is { } fallo ? throw fallo : new([.. SinAplicar.Take(tramos * ObtenerVeredictosSinAplicarInboundQuery.Tramo)], TotalSinAplicar ?? SinAplicar.Count);
        }

        private Result<CierreVeredictoInbound> Cerrar(CerrarVeredictoInboundCommand comando)
        {
            Cerrados.Add(comando.VeredictoId);
            if (RespuestaAlCerrar.EsExitoso) SinAplicar.RemoveAll(v => v.Id == comando.VeredictoId);
            return RespuestaAlCerrar;
        }

        public Exception? Excepcion { get; set; }

        private Result<int> Materializar(MaterializarVeredictosInboundCommand comando)
        {
            Orden.Add("Materializar");
            if (comando.VeredictoId is { } pedido) Pedidos.Add(pedido);
            if (Revocado) return Result.Fallo<int>(AutorizacionInboundErrores.SinCapacidad);
            var vencidos = Estados.Where(e => e.Value == EstadoVeredictoInbound.EnVentana && _vencen[e.Key] < reloj.GetUtcNow())
                .Select(e => e.Key).ToList();
            foreach (var id in vencidos)
            {
                Estados[id] = Destino;
                if (Destino == EstadoVeredictoInbound.Descartado) _enVentana.Remove(id);
            }
            return Result.Exito(Destino == EstadoVeredictoInbound.Materializado ? vencidos.Count : 0);
        }

        private Result Deshacer(DeshacerVeredictoInboundCommand comando)
        {
            _lecturaCanceladaAlDeshacer.TrySetResult(_lecturaRetenida.IsCancellationRequested);
            Deshechos.Add(comando);
            if (FallaAlDeshacer)
                throw new InvalidOperationException("conexión perdida");
            if (RespuestaDeshacer.EsExitoso)
            {
                _enVentana.Remove(comando.VeredictoId);
                Estados[comando.VeredictoId] = EstadoVeredictoInbound.Deshecho;
            }
            return RespuestaDeshacer;
        }

        private Result<Guid> Transcribir(RegistrarEvidenciaInboundCommand comando)
        {
            Transcripciones.Add(comando);
            if (Excepcion is { } excepcion)
                throw excepcion;
            return Respuesta;
        }

        private Result<Guid> Registrar(RegistrarVeredictoInboundCommand comando)
        {
            Comandos.Add(comando);
            AlRegistrar?.Invoke();
            if (Excepcion is { } excepcion)
                throw excepcion;
            if (VeredictosDistintos) Respuesta = Result.Exito(Guid.NewGuid());
            if (Respuesta.EsExitoso)
            {
                _enVentana[Respuesta.Valor] = (comando.ContratoAccesoId, comando.DocumentoOrigenId);
                Estados[Respuesta.Valor] = EstadoVeredictoInbound.EnVentana;
                _vencen[Respuesta.Valor] = reloj.GetUtcNow() + VeredictoInbound.VentanaDeshacer;
                Registrados.Add(Respuesta.Valor);
                var fin = _vencen[Respuesta.Valor];
                if (Latencia > TimeSpan.Zero) reloj.Avanzar(Latencia);
                return new ResultadoVeredictoInbound(Respuesta.Valor, fin);
            }
            return Respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
            where TRequest : IRequest => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
