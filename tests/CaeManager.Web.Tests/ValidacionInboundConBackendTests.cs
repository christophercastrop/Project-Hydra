using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Web.Components.DesignSystem;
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

namespace CaeManager.Web.Tests;

/// <summary>
/// Las pantallas de validación del Tenant TCE sobre el backend de la demo mínima (DECISION_LOG 2026-11-17, opción b):
/// <see cref="ServicioValidacionInboundConBackend"/> con un mediador falso. Fija lo que cambia de comportamiento al
/// cablearlas: la cola pinta los pendientes reales, los certificados de solo conclusión solo admiten Validar y
/// para los demás documentos Validar, Rechazar y Marcar incompleto mandan <see cref="RegistrarVeredictoInboundCommand"/>
/// (Rechazar, con su causa y su motivo), el motivo sigue siendo obligatorio, el veredicto previo ofrece Deshacer durante 10 s y el
/// documento resuelto deja la cola. Datos ficticios.
/// </summary>
public class ValidacionInboundConBackendTests : BunitContext
{
    private static readonly Guid Contrato = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid DocA = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid DocB = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid TipoTce = Guid.Parse("00000000-0000-0000-0000-0000000000f1");

    private readonly MediadorFalso _mediador = new();
    private readonly OpcionesValidacionInbound _opciones = new() { Habilitado = true };

    public ValidacionInboundConBackendTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<ISender>(_mediador);
        Services.AddSingleton(Options.Create(_opciones));
        Services.AddScoped<IServicioValidacionInbound, ServicioValidacionInboundConBackend>();
        Services.AddScoped<ColaEnCursoValidacion>();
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
        var documento = _mediador.Cola.First();

        var solicitud = new SolicitudMarcarIncompleto(id, "Falta una página", "La segunda.", documento.FechaEmision, documento.FechaVencimiento);
        var sinElegir = await servicio.MarcarIncompletoAsync(solicitud with { Falta = string.Empty });
        var opcion = await servicio.MarcarIncompletoAsync(solicitud with { Falta = "No existe" });
        var vacia = await servicio.MarcarIncompletoAsync(solicitud with { Explicacion = "  " });
        var maximo = ServicioValidacionInboundConBackend.LongitudMaximaExplicacion - "Falta una página. ".Length;
        var larga = await servicio.MarcarIncompletoAsync(solicitud with { Explicacion = new string('a', maximo + 1) });
        var rechazo = await servicio.RechazarAsync(new SolicitudRechazar(id, "Incompleto", "Falta la segunda.",
            documento.FechaEmision, documento.FechaVencimiento));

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

    [Fact]
    public async Task Incompleto_guarda_la_opcion_en_catalan_y_Deshacer_devuelve_el_documento_a_la_cola()
    {
        var culturaPrevia = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
            await servicio.ObtenerColaAsync();
            var fila = _mediador.Cola[0];
            var alta = await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(
                Fila(DocA), "Falta un anexo", "El segon.", fila.FechaEmision, fila.FechaVencimiento));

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

    private IRenderedComponent<ValidacionDocumento> Detalle(Guid documento)
    {
        var cut = Render<ValidacionDocumento>(p => p.Add(x => x.Id, Fila(documento)));
        // «Al terminar, pasar al siguiente» viene marcada: se desmarca para ver el estado del documento tras el veredicto.
        cut.FindAll("input[type=checkbox]").Last().Change(false);
        return cut;
    }

    private static void Pulsar(IRenderedComponent<ValidacionDocumento> cut, string texto) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == texto).Click();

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
        cut.FindAll("button").Last(b => b.TextContent.Contains("Validar")).Click();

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

    [Fact]
    public void La_cola_pinta_los_pendientes_del_backend_sin_inventar_una_lectura_con_IA()
    {
        var cut = Render<DocumentosPorValidar>();

        cut.Markup.Should().Contain("Ana Pérez").And.Contain("Luis Gil").And.Contain("Montajes Moncayo S.L.").And.Contain("Planta Zaragoza Norte");
        cut.Markup.Should().Contain("! Sin lectura con IA").And.NotContain("✓ Todo correcto").And.NotContain("0 sin detectar");
        cut.FindAll("tbody input[type=checkbox]").Should().OnlyContain(c => c.HasAttribute("disabled"), "sin lectura con IA nada entra en lote");
    }

    [Fact]
    public void El_documento_se_abre_con_Validar_habilitado_con_descarga_del_original_y_sin_Deshacer_que_no_existe()
    {
        var cut = Detalle(DocA);

        cut.Find("section.vd-datos").TextContent.Should().Contain("Ana Pérez").And.Contain("12345678Z").And.Contain("No detectado",
            "sin lectura con IA se ve de quién es el documento por la ficha, sin inventar lo que pone el documento");
        cut.Markup.Should().Contain("La lectura con IA no está disponible todavía");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeFalse();

        // Demo P6: «Descargar» lleva al endpoint Inbound del par (contrato, Documento original) de la fila, no al de Outbound.
        var descargar = cut.Find("a.vd-descargar");
        descargar.GetAttribute("href").Should().Be($"/inbound/validacion/contratos/{Contrato}/documentos/{DocA}/archivo");
        descargar.HasAttribute("download").Should().BeTrue();
        cut.Markup.Should().NotContain("El documento todavía no se puede mostrar ni descargar aquí.");
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto, "Apto")]
    [InlineData(ConclusionAptitud.AptoConRestricciones, "Apto con restricciones")]
    [InlineData(ConclusionAptitud.NoApto, "No apto")]
    public void El_certificado_exige_transcribir_la_conclusion_y_se_registra_sin_Deshacer(
        ConclusionAptitud conclusion, string texto)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true, TipoDocumentoNombre = "Certificado de aptitud" };
        var cut = Detalle(DocA);

        cut.Find("a.vd-descargar").GetAttribute("href").Should().Be(ArchivoValidacionInboundEndpoints.Ruta(Contrato, DocA));
        foreach (var accion in new[] { "Validar", "Rechazar", "Marcar incompleto" })
            cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
        cut.Find("#vd-conclusion").Change(conclusion.ToString());
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar").HasAttribute("disabled").Should().BeTrue();
        Pulsar(cut, "Validar");
        cut.Find("[role=dialog]").TextContent.Should().Contain($"Validar con la conclusión «{texto}»")
            .And.Contain("se registra al instante").And.Contain("no se puede deshacer").And.NotContain("rechazo");
        _mediador.Transcripciones.Should().BeEmpty();
        Confirmar(cut);

        var comando = _mediador.Transcripciones.Should().ContainSingle().Subject;
        comando.Should().Be(new RegistrarEvidenciaInboundCommand(Contrato, DocA, TipoTce, conclusion,
            new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1))));
        _mediador.Comandos.Should().BeEmpty();
        cut.FindAll("#vd-conclusion").Should().BeEmpty();
        cut.Markup.Should().NotContain("Deshacer (");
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
        cut.Find("#vd-conclusion").Change(nameof(ConclusionAptitud.Apto));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("i"));
        cut.FindAll("#vd-explicacion-incompleto").Should().BeEmpty();

        var boton = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Marcar incompleto");
        boton.HasAttribute("disabled").Should().BeTrue();
        boton.GetAttribute("aria-describedby").Should().Be("vd-incompleto-no-disponible");
        var motivo = cut.Find("#vd-incompleto-no-disponible").TextContent;
        motivo.Should().Be("En estos certificados solo se registra la conclusión de aptitud. Por eso no se pueden marcar como incompletos.");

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
    [InlineData(true, "Lo subiste tú: lo valida otra persona.")]
    [InlineData(false, "Selecciona la conclusión del certificado")]
    public void La_conclusion_no_pasa_al_siguiente_certificado_y_quien_lo_subio_no_lo_valida(bool propio, string ayuda)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Cola[1] = _mediador.Cola[1] with { SoloConclusionAptitud = true, SubidoPorQuienValida = propio };
        var cut = Detalle(DocA);
        cut.Find("#vd-conclusion").Change(nameof(ConclusionAptitud.NoApto));

        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));

        cut.Find("#vd-conclusion").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().Be(propio);
        cut.Find(".vd-acciones .vd-ayuda").TextContent.Should().Be(ayuda);
        cut.Find("#vd-conclusion option").TextContent.Should().Be(propio ? "—" : ayuda);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar").HasAttribute("disabled").Should().BeTrue();
    }

    [Theory]
    [InlineData(false, "No se puede validar con las fechas del original.")]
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
        cut.Find(".vd-acciones .vd-ayuda").TextContent.Should().Be(ayuda);
        cut.Find("#vd-conclusion").HasAttribute("disabled").Should().BeTrue();
        cut.Find("#vd-conclusion option").TextContent.Should().Be("—");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Con_fechas_invertidas_se_pide_corregir_el_original_y_se_puede_volver_a_la_cola()
    {
        var original = _mediador.Cola[0];
        _mediador.Cola[0] = original with { FechaVencimiento = original.FechaEmision.AddDays(-1) };
        var cut = Detalle(DocA);

        cut.Find("#vd-ayuda-fechas").TextContent.Should().Contain("se corrijan las fechas en el documento original")
            .And.NotContain("Rechazar").And.NotContain("Marcar incompleto");
        cut.Find(".vd-acciones a[href='/inbound/validacion']").TextContent.Should().Contain("Volver a Documentos por validar");
        foreach (var accion in new[] { "Validar", "Rechazar", "Marcar incompleto" })
            cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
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
            Pulsar(cut, "Validar");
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
    [InlineData("Rechazar", "Datos erróneos", CausaRechazoEvidenciaInbound.DatosErroneos)]
    [InlineData("Marcar incompleto", "Falta un anexo", CausaRechazoEvidenciaInbound.Incompleto)]
    public void La_emision_futura_solo_impide_validar_y_llega_intacta_al_comando(string accion, string opcion, CausaRechazoEvidenciaInbound causa)
    {
        var emision = DiaDeNegocio.Hoy().AddDays(2);
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaEmision = emision, FechaVencimiento = emision.AddYears(1) };
        var cut = Detalle(DocA);

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeTrue();
        cut.Find("#vd-ayuda-fechas").TextContent.Should().Contain(accion);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeFalse();
        Pulsar(cut, accion);
        cut.Find("select").Change(opcion);
        cut.Find("textarea").Input("Revisa la fecha.");
        Pulsar(cut, accion);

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
        cut.Find("#vd-conclusion").Change(nameof(ConclusionAptitud.Apto));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("r"));
        cut.FindAll("#vd-explicacion-rechazo").Should().BeEmpty();

        var boton = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar");
        boton.GetAttribute("aria-describedby").Should().Be("vd-rechazo-no-disponible");
        var motivo = cut.Find("#vd-rechazo-no-disponible").TextContent;
        motivo.Should().Contain("No se puede rechazar este certificado");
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
            fila.FechaVencimiento, true, [], conclusion));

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
        cut.Find("#vd-conclusion").Change(nameof(ConclusionAptitud.NoApto));
        Pulsar(cut, "Validar");
        Confirmar(cut);

        _mediador.Transcripciones.Should().ContainSingle();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeFalse();
        cut.Markup.Should().NotContain("Deshacer (");
        cut.Render(p => p.Add(x => x.Id, Fila(DocB)));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeTrue();
        cut.Find("#vd-conclusion").GetAttribute("value").Should().BeNullOrEmpty();
    }

    [Fact]
    public void Validar_manda_el_veredicto_previo_y_ofrece_Deshacer_durante_su_ventana()
    {
        var cut = Detalle(DocA);

        Pulsar(cut, "Validar");
        // Sin lectura con IA la pantalla pide confirmarlo antes de registrar.
        _mediador.Comandos.Should().BeEmpty();
        Confirmar(cut);

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        (comando.ContratoAccesoId, comando.DocumentoOrigenId, comando.TipoDocumentoId, comando.Rechazo)
            .Should().Be((Contrato, DocA, TipoTce, (RechazoInicialEvidenciaInbound?)null));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)),
            "el Command solo registra el veredicto si el original conserva las fechas que vio el Gestor CAE");
        cut.Markup.Should().Contain("Deshacer (", "B-22: el veredicto queda 10 s en su ventana de Deshacer");
        cut.FindAll("button").Where(b => b.TextContent.Trim() == "Validar").Should().OnlyContain(b => b.HasAttribute("disabled"),
            "el documento ya tiene veredicto");
    }

    [Fact]
    public void Rechazar_exige_explicacion_y_manda_causa_y_motivo_literal()
    {
        var cut = Detalle(DocA);

        Pulsar(cut, "Rechazar");
        cut.Find("textarea").Input("   ");
        Pulsar(cut, "Rechazar");
        _mediador.Comandos.Should().BeEmpty("sin explicación no sale ningún rechazo");

        cut.Find("select").Change("Fuera de vigencia");
        cut.Find("textarea").Input("La fecha de emisión es de 2019.");
        Pulsar(cut, "Rechazar");

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        comando.Rechazo.Should().Be(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.CaducadoAlPresentar, "La fecha de emisión es de 2019."));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)));
        cut.Markup.Should().Contain("Deshacer (");
    }

    [Theory]
    [InlineData("es-ES", "Marcar incompleto", "Elige qué falta en la lista.", "Marcado como incompleto, vuelve a la Empresa contratista")]
    [InlineData("ca-ES", "Marcar com a incomplet", "Tria què falta a la llista.", "Marcat com a incomplet, torna a l'Empresa contractista")]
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
        Pulsar(cut, "Marcar incompleto");
        cut.Find("select").Change("Otro");
        var maximo = ServicioValidacionInboundConBackend.LongitudMaximaExplicacion;
        var explicacion = new string('a', maximo);
        cut.Find("#vd-explicacion-incompleto").Input(explicacion);
        cut.Find("#vd-limite-incompleto").TextContent.Trim().Should().Be($"{maximo} de {maximo} caracteres.");

        cut.Find("select").Change("Falta un anexo");
        var limite = maximo - "Falta un anexo. ".Length;
        cut.Find("#vd-limite-incompleto").TextContent.Should().Contain($"{maximo} de {limite} caracteres.")
            .And.Contain($"La explicación no puede superar {limite} caracteres.");
        Pulsar(cut, "Marcar incompleto");
        _mediador.Comandos.Should().BeEmpty();

        cut.Find("select").Change("Otro");
        Pulsar(cut, "Marcar incompleto");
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
                Pulsar(cut, "Marcar incompleto");
        }

        await MarcarIncompleto();
        _mediador.Comandos.Should().BeEmpty();
        cut.Find("select").Change("Falta un anexo");
        cut.Find("textarea").Input("  El segundo.  ");
        await MarcarIncompleto();

        var comando = _mediador.Comandos.Should().ContainSingle().Subject;
        comando.Rechazo.Should().Be(new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Incompleto, "Falta un anexo. El segundo."));
        comando.FechasVistas.Should().Be(new FechasDocumentoVistas(new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)));
        comando.Lote.Should().BeNull();
        cut.Markup.Should().Contain("Marcado como incompleto").And.Contain("Falta un anexo").And.Contain("Deshacer (");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Las_fechas_del_original_son_de_solo_lectura_y_la_ayuda_solo_ofrece_acciones_admitidas(bool soloConclusion)
    {
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = soloConclusion };
        var cut = Detalle(DocA);

        var fechas = cut.Find("section[aria-labelledby=vd-fechas]");
        fechas.GetAttribute("tabindex").Should().Be("0");
        fechas.GetAttribute("aria-describedby").Should().Be("vd-fechas-original vd-ayuda-fechas");
        fechas.QuerySelectorAll("input, select, button, textarea, [contenteditable]").Should().BeEmpty();
        cut.FindAll("#vd-fechas-original dt").Select(d => d.TextContent).Should().Equal("Emisión", "Vencimiento");
        cut.FindAll("#vd-fechas-original dd").Select(d => d.TextContent).Should().Equal("01/03/2026", "01/03/2027");
        var ayuda = cut.Find("#vd-ayuda-fechas").TextContent;
        if (soloConclusion)
            ayuda.Should().Contain("no lo valides").And.NotContain("Rechazar").And.NotContain("Marcar incompleto");
        else
            ayuda.Should().Contain("Rechazar").And.Contain("Marcar incompleto").And.Contain("explica el motivo");
    }

    [Theory]
    [InlineData("Validar")]
    [InlineData("Rechazar")]
    [InlineData("Marcar incompleto")]
    public void La_decision_conserva_la_emision_y_la_ausencia_de_vencimiento_del_original(string accion)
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
        if (accion == "Validar")
            Confirmar(cut);
        else
        {
            if (accion == "Marcar incompleto")
                cut.Find("select").Change("Falta la firma o el sello");
            cut.Find("textarea").Input("Falta la firma.");
            Pulsar(cut, accion);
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
        var validar = await servicio.ValidarAsync(new SolicitudValidar(id, fila.FechaEmision.AddDays(-1), fila.FechaVencimiento, true, []));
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

        Pulsar(cut, "Validar");
        Confirmar(cut);

        _mediador.Comandos.Should().ContainSingle();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeFalse(
            "el veredicto no se registró: el documento sigue pendiente");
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
        propio.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeTrue();
        propio.FindAll("button").Single(b => b.TextContent.Trim() == "Rechazar").HasAttribute("disabled").Should().BeFalse();

        var ajeno = Detalle(DocB);
        ajeno.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeFalse();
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

            Pulsar(cut, "Validar");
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
        cut.Find("#vd-conclusion").Change(nameof(ConclusionAptitud.Apto));

        Pulsar(cut, "Validar");
        Confirmar(cut);

        _mediador.Transcripciones.Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje)
            .Should().Contain("Mientras actúas en nombre de otro usuario no se puede validar.");
    }

    [Fact]
    public void Una_validacion_del_Command_se_dice_en_la_pantalla_y_el_documento_sigue_pendiente()
    {
        _mediador.Excepcion = new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure("Rechazo.Motivo", "Indica el motivo del rechazo.")]);
        var cut = Detalle(DocA);

        Pulsar(cut, "Rechazar");
        cut.Find("#vd-explicacion-rechazo").GetAttribute("maxlength").Should().Be("1000", "el límite del motivo literal");
        cut.Find("textarea").Input("Falta la firma.");
        Pulsar(cut, "Rechazar");

        _mediador.Comandos.Should().ContainSingle();
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje)
            .Should().Contain("Indica el motivo del rechazo.", "no cae al límite de errores de la página");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Validar").HasAttribute("disabled").Should().BeFalse();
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
            Pulsar(cut, "Validar");
            Confirmar(cut);

            cut.FindAll("#vd-fechas-original dd").Last().TextContent.Should().Be("01/06/2027");
            Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().Contain(aviso);
            _mediador.Respuesta = Result.Exito(Guid.NewGuid());
            Pulsar(cut, "Validar");
            Confirmar(cut);
            _mediador.Comandos.Select(c => c.FechasVistas.Vencimiento).Should().Equal(new DateOnly(2027, 3, 1), corregido);
        });
    }

    [Theory]
    [InlineData("Rechazar", "Datos erróneos")]
    [InlineData("Marcar incompleto", "Falta un anexo")]
    public void Si_el_documento_ya_no_admite_la_accion_el_conflicto_cierra_el_formulario(string accion, string opcion)
    {
        var cut = Detalle(DocA);
        Pulsar(cut, accion);
        cut.Find("select").Change(opcion);
        cut.Find("textarea").Input("Revisa la fecha.");
        _mediador.Cola[0] = _mediador.Cola[0] with { SoloConclusionAptitud = true };
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        Pulsar(cut, accion);

        cut.FindAll("#vd-conclusion").Should().ContainSingle();
        cut.FindAll("textarea").Should().BeEmpty();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeTrue();
    }

    [Theory]
    [InlineData("Rechazar", "Datos erróneos")]
    [InlineData("Marcar incompleto", "Falta un anexo")]
    public void Tras_un_conflicto_se_conserva_el_borrador_y_se_reintenta_con_las_fechas_nuevas(string accion, string opcion)
    {
        var cut = Detalle(DocA);
        Pulsar(cut, accion);
        cut.Find("select").Change(opcion);
        cut.Find("textarea").Input("Revisa la segunda página.");
        var corregido = new DateOnly(2027, 6, 1);
        _mediador.Cola[0] = _mediador.Cola[0] with { FechaVencimiento = corregido };
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        Pulsar(cut, accion);

        cut.Find("select option[selected]").GetAttribute("value").Should().Be(opcion);
        cut.Find("textarea").GetAttribute("value").Should().Be("Revisa la segunda página.");
        _mediador.Respuesta = Result.Exito(Guid.NewGuid());
        Pulsar(cut, accion);
        _mediador.Comandos.Select(c => c.FechasVistas.Vencimiento).Should().Equal(new DateOnly(2027, 3, 1), corregido);
        _mediador.Comandos.Last().Rechazo.Should().Be(_mediador.Comandos.First().Rechazo);
    }

    [Fact]
    public async Task Un_conflicto_al_guardar_no_atribuye_el_cambio_al_original()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        var fila = _mediador.Cola[0];
        _mediador.Respuesta = Result.Fallo<Guid>(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Conflicto al guardar."));

        var respuesta = await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), fila.FechaEmision, fila.FechaVencimiento, true, []));

        respuesta.Mensaje.Should().Be("No se pudo registrar la decisión sobre el documento. Vuelve a abrirlo y revisa su estado.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_conflicto_de_fechas_se_dice_y_la_fila_se_relee_con_las_del_original(bool incompleto)
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        await servicio.ObtenerColaAsync();
        _mediador.Respuesta = Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("el Documento original"));
        var vencimientoCorregido = new DateOnly(2027, 6, 1);
        var corregido = Pendiente(DocA, "Ana Pérez") with { FechaVencimiento = vencimientoCorregido };
        _mediador.Cola[_mediador.Cola.FindIndex(p => p.DocumentoOrigenId == DocA)] = corregido;

        var veredicto = incompleto
            ? await servicio.MarcarIncompletoAsync(new SolicitudMarcarIncompleto(Fila(DocA), "Falta un anexo", "El segundo.",
                new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1)))
            : await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), new DateOnly(2026, 3, 1),
                new DateOnly(2027, 3, 1), ConfirmadoConErrores: false, DestinosAdicionales: []));

        veredicto.Valor.Should().BeNull("el veredicto no se registró");
        veredicto.Mensaje.Should().Contain("Vuelve a abrirlo");
        var documento = await servicio.ObtenerDocumentoAsync(Fila(DocA));
        documento.Valor!.Vencimiento.Should().Be(vencimientoCorregido,
            "la ficha vuelve a leer el original en vez de seguir mostrando el vencimiento anterior");
    }

    [Fact]
    public void Un_tipo_que_el_catalogo_del_Tenant_TCE_no_tiene_no_llega_al_backend()
    {
        _mediador.Cola.Clear();
        _mediador.Cola.Add(Pendiente(DocA, "Ana Pérez", tipo: Guid.Empty) with { TipoDocumentoId = null });
        var cut = Detalle(DocA);

        Pulsar(cut, "Validar");
        Confirmar(cut);

        _mediador.Comandos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_resuelto_deja_la_cola()
    {
        var servicio = Services.GetRequiredService<IServicioValidacionInbound>();
        var cut = Detalle(DocA);
        Pulsar(cut, "Validar");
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
        var registrado = await servicio.ValidarAsync(new SolicitudValidar(Fila(DocA), new DateOnly(2026, 3, 1),
            new DateOnly(2027, 3, 1), ConfirmadoConErrores: false, DestinosAdicionales: []));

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

    private sealed class MediadorFalso : IMediator
    {
        public List<DocumentoPendienteInboundDto> Cola { get; } = [];
        public List<RegistrarVeredictoInboundCommand> Comandos { get; } = [];
        public List<RegistrarEvidenciaInboundCommand> Transcripciones { get; } = [];
        public List<DeshacerVeredictoInboundCommand> Deshechos { get; } = [];
        public List<string> Orden { get; } = [];
        public Result RespuestaDeshacer { get; set; } = Result.Exito();
        public int Consultas { get; private set; }

        // Los pares con un veredicto registrado y no deshecho, por veredicto: la consulta real no los lista mientras el
        // veredicto está en ventana.
        private readonly Dictionary<Guid, (Guid Contrato, Guid Documento)> _enVentana = [];

        private List<DocumentoPendienteInboundDto> Consultar()
        {
            Consultas++;
            Orden.Add("Cola");
            return Cola.Where(p => !_enVentana.ContainsValue((p.ContratoAccesoId, p.DocumentoOrigenId))).ToList();
        }
        public Result<Guid> Respuesta { get; set; } = Result.Exito(Guid.NewGuid());

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta = request switch
            {
                MaterializarVeredictosInboundCommand => Materializar(),
                ObtenerColaValidacionInboundQuery => Consultar(),
                RegistrarVeredictoInboundCommand comando => Registrar(comando),
                RegistrarEvidenciaInboundCommand transcripcion => Transcribir(transcripcion),
                DeshacerVeredictoInboundCommand deshacer => Deshacer(deshacer),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta);
        }

        public Exception? Excepcion { get; set; }

        private Result<int> Materializar()
        {
            Orden.Add("Materializar");
            return Result.Exito(0);
        }

        private Result Deshacer(DeshacerVeredictoInboundCommand comando)
        {
            Deshechos.Add(comando);
            if (RespuestaDeshacer.EsExitoso)
                _enVentana.Remove(comando.VeredictoId);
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
            if (Excepcion is { } excepcion)
                throw excepcion;
            if (Respuesta.EsExitoso)
                _enVentana[Respuesta.Valor] = (comando.ContratoAccesoId, comando.DocumentoOrigenId);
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
