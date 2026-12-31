using System.Net;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;
using SinEfecto = CaeManager.Web.Tests.IngestaEnUnaConversacionCargadaTests.SinEfecto;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un evento de Microsoft 365 con varios correos, que se guardan juntos. Con el <see cref="CaeManagerDbContext"/> real y los
/// índices únicos del modelo: hasta el guardado, la base no conoce lo que ya se ha ingerido del mismo evento.
/// </summary>
public class IngestaDeVariosCorreosTests : HiloReasignadoEnOtroCircuito, IDeteccionRelevanciaCaeService
{
    private static readonly DateTime Fecha = DateTime.UtcNow.AddMinutes(-30);

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, Buzon>();
    private readonly Almacen _almacen = new();
    private Guid _buzonId;
    private ProveedorPlataformaCaeCandidatoDto? _plataforma;
    private int _relevanciasEvaluadas;

    /// <summary>Al resolver quién es esta dirección sale una excepción, como si la base no respondiera.</summary>
    private string? _participanteQueFalla;

    private Buzon Graph => (Buzon)(object)_graph;

    [Fact]
    public async Task Si_falla_la_segunda_pagina_se_espera_y_al_recuperarla_entra_un_solo_correo_con_ambos_archivos()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"));
        using var http = new HttpClient(new AdjuntosEnDosPaginas());
        Graph.Lector = new Microsoft365GraphClient(http, Options.Create(new Microsoft365GraphOptions()),
            NullLogger<Microsoft365GraphClient>.Instance);

        await IngerirAsync();

        Graph.Descargados.Should().BeEmpty();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, []);
        await using (var lectura = CrearContexto(_tenant))
            (await lectura.EventosWebhook.SingleAsync()).Intentos.Should().Be(0);

        await IngerirAsync();

        Graph.Descargados.Should().Equal("a", "b");
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "a.pdf b.pdf"));
    }

    private sealed class AdjuntosEnDosPaginas : HttpMessageHandler
    {
        private int _continuaciones;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string enlace = "https://graph.microsoft.com/v1.0/me/messages/msg-1/attachments?$skip=1";
            var segunda = request.RequestUri!.AbsoluteUri == enlace;
            if (segunda && ++_continuaciones == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var json = segunda
                ? """{"value":[{"id":"a","name":"a.pdf"},{"id":"b","name":"b.pdf","contentType":"application/pdf","size":1}]}"""
                : $$$"""
                    {"from":{"emailAddress":{"address":"contacto@ejemplo.es"}},"receivedDateTime":"{{{Fecha:O}}}",
                     "subject":"Consulta","conversationId":"hilo-1","body":{"content":"Hola"},"hasAttachments":true,
                     "attachments":[{"id":"a","name":"a.pdf","contentType":"application/pdf","size":1}],
                     "attachments@odata.nextLink":"{{{enlace}}}"}
                    """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    [Fact]
    public async Task Los_correos_de_un_hilo_nuevo_quedan_en_una_conversacion_con_un_acuse_y_el_de_otro_hilo_en_la_suya()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: 5), Correo("msg-3", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.HiloExternoId, Correos(h))).Should().BeEquivalentTo([("hilo-1", "msg-1 msg-2"), ("hilo-2", "msg-3")]);
        hilos.Single(h => h.HiloExternoId == "hilo-1").FechaUltimoMensajeUtc.Should().Be(Fecha.AddMinutes(5));
    }

    /// <summary>El primero en llegar no tiene por qué ser el más antiguo: la conversación enseña la fecha del último.</summary>
    [Fact]
    public async Task Un_correo_anterior_que_llega_despues_no_atrasa_la_conversacion()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1", minutos: -60));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        Correos(hilo).Should().Be("msg-1 msg-2");
        hilo.FechaUltimoMensajeUtc.Should().Be(Fecha);
    }

    [Fact]
    public async Task Un_correo_repetido_en_el_mismo_aviso_consta_una_vez_y_se_lee_una_vez()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        await IngerirAsync();

        Graph.Leidos.Should().Equal("msg-1", "msg-2");
        await using var lectura = CrearContexto(_tenant);
        Correos((await HilosAsync(lectura)).Should().ContainSingle().Subject).Should().Be("msg-1 msg-2");
    }

    /// <summary>El automático se queda en la cerrada mientras no haya otra; en cuanto una persona la continúa, va a la nueva.</summary>
    [Fact]
    public async Task Los_correos_de_un_hilo_cerrado_quedan_en_una_sola_continuacion_sin_acuse()
    {
        var cerrada = new Conversacion("Hilo");
        await SembrarBuzonAsync([cerrada]);
        Graph.Entrega(
            Automatico("auto-1"), Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"), Automatico("auto-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Should().BeEmpty();
        await using var lectura = CrearContexto(_tenant);
        var hilos = await HilosAsync(lectura);
        hilos.Select(h => (h.ConversacionAnteriorId, Correos(h))).Should().BeEquivalentTo(
            [((Guid?)null, "auto-1"), (cerrada.Id, "auto-2 msg-1 msg-2")]);

        static MensajeGraphDto Automatico(string id) =>
            Correo(id, "hilo-1") with { Cabeceras = [new("Auto-Submitted", "auto-replied")] };
    }

    /// <summary>Un correo que no se puede ingerir se reintenta él; los demás del aviso constan desde el primer intento.</summary>
    [Theory]
    [InlineData("contacto@ejemplo.es", "")]
    [InlineData("con\0tacto@ejemplo.es", "Hola")]
    [InlineData(null, "Hola")]
    public async Task Un_correo_que_no_se_puede_ingerir_no_impide_guardar_los_demas(string? remitente, string cuerpo)
    {
        await SembrarBuzonAsync();
        var malo = Correo("msg-malo", "hilo-1", cuerpo: cuerpo) with { Remitente = remitente ?? new string('a', 320) + "@ejemplo.es" };
        Graph.Entrega(malo, Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-2");
        await ComprobarAsync(intentos: 1);

        (await IngerirAsync()).AcusesPendientes.Should().BeEmpty("los acuses de los demás ya salieron");
        await ComprobarAsync(intentos: 2);

        async Task ComprobarAsync(int intentos)
        {
            await using var lectura = CrearContexto(_tenant);
            (await HilosAsync(lectura)).Select(Correos).Should().BeEquivalentTo("msg-1", "msg-2");
            var evento = await lectura.EventosWebhook.SingleAsync();
            evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
            evento.Intentos.Should().Be(intentos);
        }
    }

    [Fact]
    public async Task Lo_que_la_base_no_admite_en_un_correo_se_sustituye_o_se_deja_fuera()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1", cuerpo: "Ho\0la") with
        {
            Asunto = "Con\0sulta",
            Participantes = [new(new string('a', 320) + "@ejemplo.es", RolParticipante.Para), new("a\0@ejemplo.es", RolParticipante.Cc)]
        });

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Should().ContainSingle().Subject;
        hilo.Asunto.Should().Be("Con\uFFFDsulta");
        hilo.Mensajes.Single().CuerpoHtml.Should().Be("Ho\uFFFDla");
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
    }

    /// <summary>La relevancia CAE es una por conversación, y se vuelve a evaluar con cada correo mientras no sea accionable.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Los_correos_de_un_hilo_con_Cliente_empresarial_dejan_una_clasificacion_de_relevancia(bool hiloCerrado)
    {
        await SembrarBuzonAsync(hiloCerrado ? [new Conversacion("Hilo", _clienteEmpresarialEnCartera)] : [], hiloCerrado ? null : _clienteEmpresarialEnCartera);
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-1"));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        var hilo = (await HilosAsync(lectura)).Single(h => h.Estado != EstadoConversacion.Cerrada);
        Correos(hilo).Should().Be("msg-1 msg-2");
        (await lectura.ClasificacionesRelevanciaCae.SingleAsync()).ConversacionId.Should().Be(hilo.Id);
        _relevanciasEvaluadas.Should().Be(2);
    }

    /// <summary>Del resumen de una Plataforma CAE se guarda el último por Cliente empresarial; el que lo repite no aporta nada.</summary>
    [Fact]
    public async Task Dos_resumenes_de_una_Plataforma_CAE_en_un_aviso_dejan_uno_y_el_repetido_se_marca()
    {
        await SembrarBuzonAsync([], _clienteEmpresarialEnCartera);
        _plataforma = new(Guid.NewGuid(), "Plataforma", true);
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        (await lectura.UltimosResumenesNotificacionPlataforma.SingleAsync()).ProveedorPlataformaCaeId.Should().Be(_plataforma.Id);
        (await lectura.ClasificacionesRuidoMensaje.Select(c => c.Motivo).ToListAsync())
            .Should().ContainSingle(m => m == MotivoRuidoMensaje.ResumenSinCambios).And.Subject.Should().HaveCount(2);
    }

    /// <summary>
    /// El almacén no guarda nada: los correos entran igual, con su acuse y el aviso de que faltan archivos, y el siguiente intento
    /// solo completa los archivos.
    /// </summary>
    [Fact]
    public async Task Si_falla_el_almacen_los_correos_entran_con_un_aviso_y_el_proximo_intento_los_completa()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"), ConArchivos("msg-2", "c"), Correo("msg-3", "hilo-3"));

        var ingesta = await IngerirAsync(new Almacen { Caido = true });

        Graph.Descargados.Should().Equal(["a"], "si el almacén acaba de fallar, no se descarga más");
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-3");
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1", "msg-1", "msg-2"], ("msg-1", ""), ("msg-2", ""), ("msg-3", ""));

        ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Should().BeEmpty("ya salieron");
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "a b"), ("msg-2", "c"), ("msg-3", ""));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.AdjuntosMensaje.ToListAsync()).Should().OnlyContain(
            a => a.FechaIngestaUtc != null, "la lectura en segundo plano los busca por esa fecha, lleguen cuando lleguen");
    }

    /// <summary>Completar no repite lo guardado, tampoco si el nombre llega con espacios o sin tamaño.</summary>
    [Fact]
    public async Task Al_completar_un_correo_solo_se_guardan_los_archivos_que_faltan()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1") with
        {
            Adjuntos =
            [
                new("a1", "firma.png", "image/png", 5), new("a2", "firma.png", "image/png", 9), new("a3", " informe.pdf ", "application/pdf", 5),
                new("a4", "sin-tamano.pdf", "application/pdf", -1), new("a5", "otro.pdf", "application/pdf", 5)
            ]
        });
        Graph.Contenidos["a2"] = [2];
        Graph.Contenidos["a5"] = [5];
        Graph.Fallos["a2"] = Graph.Fallos["a5"] = "Integraciones.Microsoft365.ErrorApi";

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1", "msg-1"], ("msg-1", "firma.png informe.pdf sin-tamano.pdf"));

        Graph.Fallos.Clear();
        Graph.Descargados.Clear();
        var completado = await IngerirAsync();

        Graph.Descargados.Should().Equal(["a1", "a2", "a5"], "se comparan los homónimos por contenido aunque Graph indique tamaños distintos");
        completado.ArchivosGuardados.Should().HaveCount(2);
        completado.ArchivosGuardados.SelectMany(clave => _almacen.Contenidos[clave]).Should().Equal(new byte[] { 2, 5 });
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "firma.png firma.png informe.pdf otro.pdf sin-tamano.pdf"));
    }

    /// <summary>
    /// Si aún falta un homónimo se completa lo demás y se conserva su aviso. Al poder comparar ambos,
    /// se guarda exactamente el que faltaba, aunque Graph no dé el tamaño.
    /// </summary>
    [Theory]
    [InlineData("a1", 5)]
    [InlineData("a2", 5)]
    [InlineData("a2", -1)]
    public async Task El_aviso_del_homonimo_que_falta_se_queda_hasta_que_se_guarda_su_contenido(string falla, long tamano)
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1") with
        {
            Adjuntos = [new("a1", "a", "image/png", tamano), new("a2", "a", "image/png", tamano), new("b1", "b", "application/pdf", 5)]
        });
        Graph.Contenidos["a2"] = [2];
        Graph.Fallos[falla] = Graph.Fallos["b1"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1", "msg-1"], ("msg-1", "a"));

        Graph.Fallos.Remove("b1");
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", "a b"));

        Graph.Fallos.Clear();
        var completado = await IngerirAsync();

        var clave = completado.ArchivosGuardados.Should().ContainSingle().Which;
        _almacen.Contenidos[clave].Should().Equal(falla == "a1" ? (byte)1 : (byte)2);
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "a a b"));
    }

    [Fact]
    public async Task Si_un_homonimo_no_se_puede_descargar_nunca_su_aviso_se_queda()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1") with
        {
            Adjuntos = [new("a1", "a", "image/png", 5), new("a2", "a", "image/png", 5), new("b1", "b", "application/pdf", 5)]
        });
        Graph.Fallos["a2"] = CodigosErrorMicrosoft365.AdjuntoNoDescargable;
        Graph.Fallos["b1"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        Graph.Fallos.Remove("b1");
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1"], ("msg-1", "a b"));
    }

    /// <summary>Hay un aviso por archivo: guardar uno de los que faltaban retira el suyo, aunque el otro ya no esté en el correo.</summary>
    [Fact]
    public async Task De_dos_archivos_que_faltaban_llega_uno_y_queda_el_aviso_del_otro()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"));
        Graph.Fallos["a"] = Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1", "msg-1"], ("msg-1", ""));

        Graph.Fallos.Clear();
        Graph.Entrega(ConArchivos("msg-1", "b"));
        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1"], ("msg-1", "b"));
    }

    /// <summary>Un archivo añadido al correo entre dos intentos se guarda, pero no ocupa el sitio del que faltaba.</summary>
    [Fact]
    public async Task Un_archivo_anadido_al_correo_no_retira_el_aviso_del_que_falta()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"));
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();

        Graph.Entrega(ConArchivos("msg-1", "a", "c"));
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", "c"));

        Graph.Fallos.Clear();
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "a c"));
    }

    /// <summary>Quien respondía sin ver los archivos nuevos vuelve a abrir la conversación. Si no llega ninguno, no cambia nada.</summary>
    [Fact]
    public async Task La_conversacion_cambia_de_version_solo_si_recibe_archivos_y_conserva_su_estado()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"));
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        await using (var resolver = CrearContexto(_tenant))
        {
            (await resolver.Conversaciones.SingleAsync(c => c.ConexionIntegracionId == _buzonId)).CambiarEstado(EstadoConversacion.Resuelta, DateTime.UtcNow);
            await resolver.SaveChangesAsync();
        }
        var antes = await LeerAsync();

        await IngerirAsync();
        (await LeerAsync()).Should().Be(antes, "no ha llegado ningún archivo");

        Graph.Fallos.Clear();
        await IngerirAsync();
        var despues = await LeerAsync();
        despues.Version.Should().NotBe(antes.Version);
        despues.Estado.Should().Be(EstadoConversacion.Resuelta);

        async Task<(Guid Version, EstadoConversacion Estado)> LeerAsync()
        {
            await using var lectura = CrearContexto(_tenant);
            var conversacion = await lectura.Conversaciones.SingleAsync(c => c.ConexionIntegracionId == _buzonId);
            return (conversacion.Version, conversacion.Estado);
        }
    }

    /// <summary>Quitar del correo el archivo que faltaba no lo completa: aquí no llegó nunca.</summary>
    [Fact]
    public async Task Si_el_archivo_que_faltaba_ya_no_esta_en_el_correo_el_aviso_se_queda()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"));
        Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();

        Graph.Entrega(ConArchivos("msg-1", "a"));
        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1"], ("msg-1", "a"));
    }

    /// <summary>Entre dos intentos alguien borra el correo del buzón: ya consta, y su aviso también.</summary>
    [Fact]
    public async Task Un_correo_que_desaparece_del_buzon_antes_de_completarse_conserva_lo_recibido_y_su_aviso()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b"));
        Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();

        Graph.Fallos["msg-1"] = CodigosErrorMicrosoft365.MensajeNoEncontrado;
        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1"], ("msg-1", "a"));
    }

    /// <summary>La lectura de Graph espera sin consumir el último intento ni perder el aviso.</summary>
    [Theory]
    [InlineData("a", "Integraciones.Microsoft365.ErrorApi")]
    [InlineData("msg-1", "Integraciones.Microsoft365.ErrorApi")]
    [InlineData("msg-1", Buzon.QueLanza)]
    public async Task Si_Graph_sigue_fallando_el_ultimo_intento_espera_y_el_correo_conserva_su_aviso(string falla, string codigo)
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"));
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";
        await IngerirAsync();
        Graph.Fallos[falla] = codigo;
        for (var intento = 2; intento < EventoWebhook.MaximoIntentos; intento++)
        {
            await IngerirAsync();
            await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", ""));
        }

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", ""));
        await using (var espera = CrearContexto(_tenant))
        {
            var evento = await espera.EventosWebhook.SingleAsync();
            evento.Intentos.Should().Be(EventoWebhook.MaximoIntentos - 1);
            evento.SiguienteIntentoEnUtc.Should().NotBeNull();
        }

        Graph.Fallos.Clear();
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Completado, [], ("msg-1", "a"));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.ConexionesIntegracion.SingleAsync()).HuecoPendienteDesdeUtc.Should().BeNull("el correo consta: no se ha perdido ninguno");
    }

    [Fact]
    public async Task Agotados_los_intentos_de_guardar_el_correo_se_queda_con_su_aviso()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a"));
        var caido = new Almacen { Caido = true };
        for (var intento = 1; intento < EventoWebhook.MaximoIntentos; intento++)
        {
            await IngerirAsync(caido);
            await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", ""));
        }

        await IngerirAsync(caido);
        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1"], ("msg-1", ""));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.ConexionesIntegracion.SingleAsync()).HuecoPendienteDesdeUtc.Should().BeNull("el correo consta: no se ha perdido ninguno");
    }

    /// <summary>Si repetirlo no sirve, no se repite: queda un aviso por cada uno.</summary>
    [Fact]
    public async Task Un_archivo_que_no_se_podra_guardar_nunca_no_se_reintenta()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConArchivos("msg-1", "a", "b", "c") with
        {
            Adjuntos =
            [
                new("a", "a", "application/pdf", LimitesAdjuntosCorreo.TamanoMaximoDescargaBytes + 1), new("b", "b", "application/pdf", 1),
                new("c", "c", "application/pdf", 1), new("d", "d", "application/pdf", 1)
            ]
        });
        Graph.Fallos["b"] = CodigosErrorMicrosoft365.AdjuntoNoDescargable;
        Graph.Fallos["c"] = CodigosErrorMicrosoft365.AdjuntoDemasiadoGrande;

        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.Completado, ["msg-1", "msg-1", "msg-1"], ("msg-1", "d"));
    }

    /// <summary>La espera por otro correo del aviso no retiene a este, y sus archivos se completan en cuanto se puede.</summary>
    [Fact]
    public async Task Un_correo_se_completa_aunque_otro_del_evento_siga_en_espera()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-incompleto", "hilo-2"), ConArchivos("msg-1", "a"));
        Graph.Fallos["msg-incompleto"] = CodigosErrorMicrosoft365.MensajeIncompleto;
        Graph.Fallos["a"] = "Integraciones.Microsoft365.ErrorApi";

        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", ""));

        Graph.Fallos.Remove("a");
        await IngerirAsync();
        await ComprobarAsync(EstadoEventoWebhook.Pendiente, [], ("msg-1", "a"));
    }

    /// <summary>Ni una excepción al descargar ni un tamaño que no puede ser dejan fuera un correo o a los siguientes.</summary>
    [Fact]
    public async Task Un_archivo_que_falla_de_cualquier_modo_no_deja_fuera_ningun_correo()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(
            Correo("msg-1", "hilo-1") with { Adjuntos = [new("a", "a", "application/pdf", -1), new(Buzon.QueLanza, "b", "application/pdf", 1)] },
            Correo("msg-2", "hilo-2"));

        await IngerirAsync();

        await ComprobarAsync(EstadoEventoWebhook.Pendiente, ["msg-1"], ("msg-1", "a"), ("msg-2", ""));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.AdjuntosMensaje.SingleAsync()).TamanoBytes.Should().Be(1, "lo que ocupa lo descargado");
    }

    /// <summary>
    /// Lo que falla con el correo ya incorporado no lo deja a medias en silencio: entra con lo que haya, con su acuse y un aviso, y
    /// el siguiente intento hace solo lo que falta. Los demás correos del evento no esperan.
    /// </summary>
    [Fact]
    public async Task Un_correo_que_no_se_termina_de_procesar_entra_con_un_aviso_y_el_proximo_intento_lo_completa()
    {
        await SembrarBuzonAsync(clienteEmpresarialId: Guid.NewGuid());
        Graph.Entrega(ConParticipantes("msg-1"), Correo("msg-2", "hilo-2"));
        Graph.Fallos["b"] = "Integraciones.Microsoft365.ErrorApi";
        _participanteQueFalla = "dos@ejemplo.es";

        var ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-1", "msg-2");
        await ComprobarTratadoAsync(EstadoEventoWebhook.Pendiente, "a", [TipoEventoConversacion.AdjuntosSinGuardar, TipoEventoConversacion.CorreoSinCompletar], "uno@ejemplo.es");
        _relevanciasEvaluadas.Should().Be(1, "la del segundo");

        _participanteQueFalla = null;
        ingesta = await IngerirAsync();

        ingesta.AcusesPendientes.Should().BeEmpty("ya salieron");
        await ComprobarTratadoAsync(EstadoEventoWebhook.Pendiente, "a", [TipoEventoConversacion.AdjuntosSinGuardar], "uno@ejemplo.es", "dos@ejemplo.es");
        _relevanciasEvaluadas.Should().Be(2);

        Graph.Fallos.Clear();
        await IngerirAsync();

        await ComprobarTratadoAsync(EstadoEventoWebhook.Completado, "a b", [], "uno@ejemplo.es", "dos@ejemplo.es");
        _relevanciasEvaluadas.Should().Be(2, "ya estaba procesado");
    }

    /// <summary>
    /// Un aviso que trae dos veces el mismo correo lo completa una vez: la segunda compararía su resumen de plataforma consigo mismo
    /// y lo daría por repetido.
    /// </summary>
    [Fact]
    public async Task Un_correo_repetido_en_el_mismo_aviso_se_completa_una_vez()
    {
        await SembrarBuzonAsync(clienteEmpresarialId: Guid.NewGuid());
        _plataforma = new(Guid.NewGuid(), "Plataforma", true);
        Graph.Entrega(ConParticipantes("msg-1"), ConParticipantes("msg-1"));
        _participanteQueFalla = "dos@ejemplo.es";
        await IngerirAsync();

        _participanteQueFalla = null;
        await IngerirAsync();

        await ComprobarTratadoAsync(EstadoEventoWebhook.Completado, "a b", [], "uno@ejemplo.es", "dos@ejemplo.es");
        _relevanciasEvaluadas.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        var clasificacion = await lectura.ClasificacionesRuidoMensaje.SingleAsync();
        clasificacion.EsNotificacionAutomatica.Should().BeTrue("control");
        clasificacion.Motivo.Should().Be(MotivoRuidoMensaje.Ninguno);
    }

    /// <summary>Quien ya consta en el hilo con otro papel se añade con el de este correo: la bandeja busca a quien escribe por el suyo.</summary>
    [Fact]
    public async Task Al_completar_un_correo_quien_escribe_consta_como_tal_aunque_ya_participara_con_otro_papel()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(Correo("msg-1", "hilo-1") with { Participantes = [new("dos@ejemplo.es", RolParticipante.Para)] },
            Correo("msg-2", "hilo-1") with { Participantes = [new(" DOS@ejemplo.es ", RolParticipante.De), new("dos@ejemplo.es", RolParticipante.Para)] });
        _participanteQueFalla = " DOS@ejemplo.es ";
        await IngerirAsync();

        _participanteQueFalla = null;
        await IngerirAsync();

        await using var lectura = CrearContexto(_tenant);
        (await lectura.Set<ParticipanteConversacion>().Select(p => p.Rol).ToListAsync())
            .Should().BeEquivalentTo([RolParticipante.Para, RolParticipante.De]);
        (await lectura.EventosConversacion.AnyAsync()).Should().BeFalse();
    }

    /// <summary>Agotados los intentos, el correo ya estaba: el evento se da por resuelto y queda el aviso.</summary>
    [Fact]
    public async Task Agotados_los_intentos_el_correo_sin_procesar_del_todo_se_queda_con_su_aviso()
    {
        await SembrarBuzonAsync();
        Graph.Entrega(ConParticipantes("msg-1"));
        _participanteQueFalla = "dos@ejemplo.es";

        for (var intento = 1; intento <= EventoWebhook.MaximoIntentos; intento++)
        {
            await IngerirAsync();
            await ComprobarTratadoAsync(
                intento < EventoWebhook.MaximoIntentos ? EstadoEventoWebhook.Pendiente : EstadoEventoWebhook.Completado,
                "a b", [TipoEventoConversacion.CorreoSinCompletar], "uno@ejemplo.es");
        }
    }

    private static MensajeGraphDto ConParticipantes(string id) => ConArchivos(id, "a", "b") with
    {
        Participantes = [new("uno@ejemplo.es", RolParticipante.Para), new("dos@ejemplo.es", RolParticipante.Cc)]
    };

    /// <summary>Cómo quedó «msg-1»: sus archivos, sus avisos y quién participa, una vez cada uno; y siempre con su clasificación.</summary>
    private async Task ComprobarTratadoAsync(
        EstadoEventoWebhook estado, string archivos, TipoEventoConversacion[] avisos, params string[] participantes)
    {
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(estado);
        var mensaje = await lectura.Mensajes.Include(m => m.Adjuntos).SingleAsync(m => m.MensajeExternoId == "msg-1");
        string.Join(' ', mensaje.Adjuntos.Select(a => a.NombreArchivo).Order()).Should().Be(archivos);
        (await lectura.ClasificacionesRuidoMensaje.CountAsync(c => c.MensajeId == mensaje.Id)).Should().Be(1);
        (await lectura.EventosConversacion.ToListAsync()).Select(e => (e.Tipo, e.ReferenciaId)).Should()
            .BeEquivalentTo(avisos.Select(a => (a, mensaje.Id)));
        (await lectura.Set<ParticipanteConversacion>().Where(p => p.ConversacionId == mensaje.ConversacionId).Select(p => p.Email).ToListAsync())
            .Should().BeEquivalentTo(participantes);
    }

    private sealed class Participantes(Func<string, bool> falla) : IResolucionParticipanteConversacionService
    {
        public Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverAsync(
            string email, Guid? clienteId, CancellationToken cancellationToken = default) => falla(email)
            ? throw new TimeoutException("La base no responde.")
            : Task.FromResult((TipoParticipanteOrigen.Desconocido, (Guid?)null));
    }

    private static MensajeGraphDto ConArchivos(string id, params string[] archivos) =>
        Correo(id, "hilo-1") with { Adjuntos = [.. archivos.Select(a => new AdjuntoGraphDto(a, a, "application/pdf", 1))] };

    private async Task ComprobarAsync(EstadoEventoWebhook estado, string[] conAviso, params (string Correo, string Archivos)[] correos)
    {
        await using var lectura = CrearContexto(_tenant);
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(estado);
        var mensajes = await lectura.Mensajes.Include(m => m.Adjuntos).Where(m => m.MensajeExternoId != null).ToListAsync();
        (await lectura.EventosConversacion.ToListAsync()).Select(e => (e.Tipo, e.ReferenciaId, e.ConversacionId, e.FechaUtc)).Should().BeEquivalentTo(
            conAviso.Select(c => mensajes.Single(m => m.MensajeExternoId == c))
                .Select(m => (TipoEventoConversacion.AdjuntosSinGuardar, m.Id, m.ConversacionId, m.FechaUtc)));
        mensajes.Select(m => (m.MensajeExternoId!, string.Join(' ', m.Adjuntos.Select(a => a.NombreArchivo).Order())))
            .Should().BeEquivalentTo(correos);
    }

    private sealed class Almacen : IFileStorageService
    {
        private int _clave;

        public bool Caido { get; init; }
        public Dictionary<string, byte[]> Contenidos { get; } = [];

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (Caido)
                throw new IOException("Almacén caído.");
            using var copia = new MemoryStream();
            await contenido.CopyToAsync(copia, cancellationToken);
            var clave = $"{++_clave}-{nombreArchivoOriginal}";
            Contenidos.Add(clave, copia.ToArray());
            return clave;
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Contenidos.Remove(identificador);
            return Task.CompletedTask;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Contenidos[identificador], writable: false));
    }

    /// <summary>Conectar de nuevo un buzón crea otra conexión: lo que entró por la anterior se salta y lo demás se guarda.</summary>
    [Theory]
    [InlineData("identidad-cae", "antes@ejemplo.es")]
    [InlineData(null, "CAE@ejemplo.es")]
    public async Task Un_correo_que_ya_entro_por_otra_conexion_del_mismo_buzon_no_se_repite(string? identidad, string direccion)
    {
        await SembrarBuzonAsync();
        var anteriorId = await SembrarConexionConCorreoAsync(identidad, direccion, "msg-1");
        Graph.Entrega(Correo("msg-1", "hilo-1"), Correo("msg-2", "hilo-2"));

        var ingesta = await IngerirAsync();

        Graph.Leidos.Should().Equal("msg-2");
        ingesta.AcusesPendientes.Select(a => a.MensajeExternoId).Should().Equal("msg-2");
        await using var lectura = CrearContexto(_tenant);
        (await HilosAsync(lectura)).Select(Correos).Should().Equal("msg-2");
        (await lectura.EventosWebhook.SingleAsync()).Estado.Should().Be(EstadoEventoWebhook.Completado);
        foreach (var conexionId in new[] { _buzonId, anteriorId })
            (await new ConversacionRepository(lectura).ObtenerMensajesExternosExistentesAsync(conexionId, ["msg-1", "msg-2", "msg-3"]))
                .Should().BeEquivalentTo("msg-1", "msg-2");
    }

    /// <summary>Con dos identidades distintas son dos buzones, aunque uno haya tenido la dirección del otro.</summary>
    [Theory]
    [InlineData("otra-identidad", "cae@ejemplo.es")]
    [InlineData(null, "otro@ejemplo.es")]
    public async Task Los_correos_de_otro_buzon_no_cuentan_como_ya_recibidos(string? identidad, string direccion)
    {
        await SembrarBuzonAsync();
        await SembrarConexionConCorreoAsync(identidad, direccion, "msg-1");

        await using var lectura = CrearContexto(_tenant);
        var repositorio = new ConversacionRepository(lectura);
        (await repositorio.ExisteMensajeExternoAsync(_buzonId, "msg-1")).Should().BeFalse();
        (await repositorio.ObtenerMensajesExternosExistentesAsync(_buzonId, ["msg-1"])).Should().BeEmpty();
    }

    private async Task<Guid> SembrarConexionConCorreoAsync(string? identidad, string direccion, string mensajeExternoId)
    {
        await using var siembra = CrearContexto(_tenant);
        var conexion = new ConexionIntegracion(direccion, "Conexión anterior");
        if (identidad is not null)
            conexion.FijarIdentidadBuzon(identidad);
        conexion.Deshabilitar();
        var hilo = new Conversacion("Hilo");
        hilo.AsociarConexion(conexion.Id, "hilo-1");
        hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Hola", Fecha, mensajeExternoId);
        siembra.AddRange(conexion, hilo);
        await siembra.SaveChangesAsync();
        return conexion.Id;
    }

    private static MensajeGraphDto Correo(string id, string hilo, int minutos = 0, string cuerpo = "Hola") => new(
        id, hilo, "Consulta", "contacto@ejemplo.es", cuerpo, Fecha.AddMinutes(minutos), [], [],
        [new("Authentication-Results", "mx.ejemplo.es; dmarc=pass header.from=ejemplo.es")]);

    private static string Correos(Conversacion hilo) => string.Join(' ', hilo.Mensajes.Select(m => m.MensajeExternoId).Order());

    private Task<List<Conversacion>> HilosAsync(CaeManagerDbContext contexto) => contexto.Conversaciones
        .Include(c => c.Mensajes).Where(c => c.ConexionIntegracionId == _buzonId).ToListAsync();

    /// <summary>Como el servicio en segundo plano: un contexto por ingesta y un único guardado al final.</summary>
    private async Task<IngestaWebhookService> IngerirAsync(IFileStorageService? almacen = null)
    {
        await using var contexto = CrearContexto(new TenantActualAmbiental { TenantId = _tenant });
        var evento = await contexto.EventosWebhook.SingleAsync();
        evento.MarcarEnProceso();
        var ingesta = Ingesta(contexto, almacen ?? _almacen);
        await ingesta.ProcesarAsync(evento, CancellationToken.None);
        await contexto.SaveChangesAsync();
        return ingesta;
    }

    /// <summary>
    /// Con los servicios reales que guardan una fila por conversación o por Plataforma CAE; lo que proponga la IA lo dice la prueba.
    /// </summary>
    private IngestaWebhookService Ingesta(CaeManagerDbContext contexto, IFileStorageService almacen) => new(
        new ConexionIntegracionRepository(contexto), new ConversacionRepository(contexto), _graph,
        new AccesoGraphService(new CredencialIntegracionRepository(contexto), _graph), almacen,
        SinEfecto.De<ISugerenciaVisitaCorreoService>(),
        Doble.De<ISugerenciaGestionCorreoService>(new ResultadoDeteccionGestionDto(null, new ResumenAgregadoGestionDto(3, 1, 0))),
        new Participantes(email => email == _participanteQueFalla),
        Doble.De<IResolucionProveedorPlataformaCaeService>((IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>)(_plataforma is null ? [] : [_plataforma])),
        new ClasificacionRuidoMensajeRepository(contexto),
        new ClasificacionRuidoMensajeService(contexto, contexto, new ClasificacionRuidoDetalleGestionRepository(contexto),
            new UltimoResumenNotificacionPlataformaRepository(contexto)),
        new RelevanciaCaeService(this, new ClasificacionRelevanciaCaeRepository(contexto), Doble.De<IInstruccionTratamientoIaService>(true),
            new TenantActualAmbiental { TenantId = _tenant }, NullLogger<RelevanciaCaeService>.Instance),
        SinEfecto.De<IAlertaCriticaService>(), NullLogger<IngestaWebhookService>.Instance, SinEfecto.De<IIntencionConversacionService>(),
        elegibilidadResponsable: null!);

    Task<Result<DeteccionRelevanciaCaeDto>> IDeteccionRelevanciaCaeService.DetectarAsync(IReadOnlyList<MensajeParaRelevanciaCae> mensajes, CancellationToken cancellationToken)
    {
        _relevanciasEvaluadas++;
        return Task.FromResult(Result.Exito(new DeteccionRelevanciaCaeDto(false, "Negociación", 80)));
    }

    private async Task SembrarBuzonAsync(Conversacion[]? cerradas = null, Guid? clienteEmpresarialId = null)
    {
        await using var siembra = CrearContexto(_tenant);
        // Los índices únicos de lo que se guarda con un correo, tal como los define el modelo. Dos tablas no las crea la base común.
        var guion = siembra.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "ClasificacionesRelevanciaCae", "UltimosResumenesNotificacionPlataforma" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            await siembra.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }

        string[] conIndice =
            ["Conversaciones", "Mensajes", "ClasificacionesRuidoMensaje", "ClasificacionesRelevanciaCae", "UltimosResumenesNotificacionPlataforma"];
        var indices = guion.Split('\n').Where(l => l.StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal)
            && !l.Contains("NumeroTicket", StringComparison.Ordinal) // lo pone un disparador de PostgreSQL.
            && conIndice.Any(t => l.Contains($" ON \"{t}\" ", StringComparison.Ordinal))).ToList();
        foreach (var tabla in conIndice)
            indices.Should().Contain(l => l.Contains($" ON \"{tabla}\" ", StringComparison.Ordinal), "control del instrumento");
        foreach (var indice in indices)
            await siembra.Database.ExecuteSqlRawAsync(indice);

        var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE", clienteEmpresarialId);
        buzon.FijarIdentidadBuzon("identidad-cae");
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        buzon.FijarAcuseAutomatico(true);
        _buzonId = buzon.Id;
        cerradas ??= [];
        foreach (var hilo in cerradas)
        {
            hilo.AsociarConexion(buzon.Id, "hilo-1");
            hilo.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow.AddDays(-1));
        }

        siembra.AddRange(cerradas);
        siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"), new EventoWebhook(buzon.Id, "{}"));
        await siembra.SaveChangesAsync();
    }

    /// <summary>Microsoft 365 con los correos de un aviso, en su orden.</summary>
    public class Buzon : EnviosConCambiosPendientesTests.Proveedor
    {
        private MensajeGraphDto[] _correos = [];

        /// <summary>Cada correo pedido, en orden.</summary>
        public List<string> Leidos { get; } = [];

        public IMicrosoft365GraphClient? Lector { get; set; }

        /// <summary>Cada archivo pedido, en orden.</summary>
        public List<string> Descargados { get; } = [];

        /// <summary>Al descargar este archivo, o al leer el correo que falla con él, sale una excepción, no un código de error.</summary>
        public const string QueLanza = "lanza";

        /// <summary>El código de error con que responde a un correo o a un archivo; con <see cref="QueLanza"/>, el correo da una excepción.</summary>
        public Dictionary<string, string> Fallos { get; } = [];

        /// <summary>Bytes por identificador para distinguir adjuntos que tienen el mismo nombre.</summary>
        public Dictionary<string, byte[]> Contenidos { get; } = [];

        public void Entrega(params MensajeGraphDto[] correos) => _correos = correos;

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            switch (metodo!.Name)
            {
                case nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion):
                    return (IReadOnlyList<string>)[.. _correos.Select(c => c.MensajeExternoId)];
                case nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync):
                    var id = argumentos!.OfType<string>().Last();
                    Leidos.Add(id);
                    if (Lector is not null)
                        return metodo.Invoke(Lector, argumentos);
                    if (Fallos.GetValueOrDefault(id) == QueLanza)
                        throw new InvalidOperationException("El circuito está abierto.");
                    return Task.FromResult(Fallos.TryGetValue(id, out var fallo)
                        ? Result.Fallo<MensajeGraphDto>(Error.Crear(fallo, "No se pudo leer."))
                        : Result.Exito(_correos.First(c => c.MensajeExternoId == id)));
                case nameof(IMicrosoft365GraphClient.ObtenerContenidoAdjuntoAsync):
                    var adjuntoId = argumentos!.OfType<string>().Last();
                    Descargados.Add(adjuntoId);
                    if (adjuntoId == QueLanza)
                        throw new InvalidOperationException("El circuito está abierto.");
                    return Task.FromResult(Fallos.TryGetValue(adjuntoId, out var codigo)
                        ? Result.Fallo<byte[]>(Error.Crear(codigo, "No se pudo descargar."))
                        : Result.Exito(Contenidos.GetValueOrDefault(adjuntoId, new byte[] { 1 })));
                default:
                    return base.Invoke(metodo, argumentos);
            }
        }
    }
}
