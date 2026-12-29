using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Xunit;

namespace CaeManager.IntegrationTests.Email;

/// <summary>
/// Auditoría del correo de activación de cuenta: el fallo de envío por
/// configuración ausente solo llegaba a <c>LogWarning</c>, nunca a
/// <c>LogError</c>, y Sentry no captura por debajo de Error — un fallo real
/// en producción no dejaba ningún rastro visible salvo revisar el log del
/// servidor a mano. Este test cierra ese camino de fallo silencioso.
/// </summary>
public class SmtpEmailServiceTests
{
    [Fact]
    public async Task Sin_Smtp_configurado_el_fallo_llega_como_error_no_como_aviso()
    {
        var logger = new LoggerEspia();
        var servicio = new SmtpEmailService(Options.Create(new SmtpEmailOptions()), logger);

        var resultado = await servicio.EnviarAsync("destino@ejemplo.com", "Asunto", "<p>Cuerpo</p>", TipoAvisoCorreo.Transaccional);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Email.NoConfigurado");
        logger.Errores.Should().ContainSingle(
            "un fallo por configuración ausente no puede quedar en Warning: es el único rastro que existe cuando " +
            "Sentry:Dsn está vacío (como en producción hoy) y el modal de activación no lo cubre — por ejemplo, " +
            "una notificación de rol ya asignado");
    }

    [Fact]
    public async Task Con_servidor_SMTP_inalcanzable_el_fallo_llega_como_error()
    {
        var logger = new LoggerEspia();
        var opciones = Options.Create(new SmtpEmailOptions
        {
            Host = "127.0.0.1",
            Puerto = 1,
            Usuario = "usuario",
            Contrasena = "contrasena",
            BuzonRemitente = "info@talveg.es",
        });
        var servicio = new SmtpEmailService(opciones, logger);

        var resultado = await servicio.EnviarAsync("destino@ejemplo.com", "Asunto", "<p>Cuerpo</p>", TipoAvisoCorreo.Transaccional);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(FalloCorreoSinEnvio.SinConexion);
        logger.Errores.Should().ContainSingle();
    }

    /// <summary>
    /// Defecto de staging: un servidor que acepta la conexión y no dice nada dejaba
    /// el envío esperando los 120 s por operación de MailKit (el alta de usuario
    /// se quedaba en «Guardando…» más de un minuto). Con el tope configurado el
    /// envío termina como error de red, sin excepción, en segundos. Servidor
    /// local en 127.0.0.1 que acepta y calla: sin red externa.
    /// </summary>
    [Fact]
    public async Task Con_servidor_SMTP_que_acepta_y_no_contesta_el_envio_vence_como_error_de_red()
    {
        using var servidor = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        servidor.Start();
        var puerto = ((System.Net.IPEndPoint)servidor.LocalEndpoint).Port;
        // Se guarda la conexión aceptada por el mismo motivo que en el test de cancelación:
        // si el GC cerrara el socket, el envío fallaría como error de red sin que venciera el tope.
        var aceptacion = servidor.AcceptTcpClientAsync();

        var logger = new LoggerEspia();
        var servicio = new SmtpEmailService(Options.Create(new SmtpEmailOptions
        {
            Host = "127.0.0.1",
            Puerto = puerto,
            Usuario = "usuario",
            Contrasena = "contrasena",
            BuzonRemitente = "info@talveg.es",
            TiempoMaximoSegundos = 1,
        }), logger);

        var reloj = System.Diagnostics.Stopwatch.StartNew();
        var resultado = await servicio.EnviarAsync("destino@ejemplo.com", "Asunto", "<p>Cuerpo</p>", TipoAvisoCorreo.Transaccional);
        reloj.Stop();

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(FalloCorreoSinEnvio.SinConexion, "no llegó a saludar: el mensaje no se transmitió");
        reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "el tope configurado manda, no los 120 s de MailKit");
        logger.Errores.Should().ContainSingle();

        using var aceptado = await aceptacion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Si cancela quien llama, la cancelación no se disfraza de error de red: el
    /// tope propio solo cubre su propio vencimiento.
    /// </summary>
    [Fact]
    public async Task Si_cancela_quien_llama_la_cancelacion_se_propaga()
    {
        using var servidor = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        servidor.Start();
        var puerto = ((System.Net.IPEndPoint)servidor.LocalEndpoint).Port;
        // Se guarda la conexión aceptada: si se descartara, el GC podría finalizar el
        // TcpClient y cerrar el socket antes de la cancelación (visto en Linux), y el
        // envío acabaría como error de red con el token aún sin cancelar.
        var aceptacion = servidor.AcceptTcpClientAsync();

        var servicio = new SmtpEmailService(Options.Create(new SmtpEmailOptions
        {
            Host = "127.0.0.1",
            Puerto = puerto,
            Usuario = "usuario",
            Contrasena = "contrasena",
            BuzonRemitente = "info@talveg.es",
            // Holgado para que, bajo carga, no venza el tope propio antes de cancelar a mano.
            TiempoMaximoSegundos = 120,
        }), new LoggerEspia());
        using var cancelacion = new CancellationTokenSource();

        var envio = servicio.EnviarAsync(
            "destino@ejemplo.com", "Asunto", "<p>Cuerpo</p>", TipoAvisoCorreo.Transaccional, cancellationToken: cancelacion.Token);

        // Se cancela con la conexión ya aceptada, no con un temporizador: bajo carga de CI
        // uno de 300 ms vencía antes de que MailKit abriera el socket, el envío se cancelaba
        // bien y la espera de la aceptación, sin tope, colgaba el bloque de integración hasta
        // que Blame lo abortaba a los 10 minutos. Toda espera del test lleva tope.
        var primero = await Task.WhenAny(aceptacion, envio).WaitAsync(TimeSpan.FromSeconds(30));
        primero.Should().BeSameAs(aceptacion, "el envío tiene que haber abierto la conexión antes de que se cancele");
        using var aceptado = await aceptacion;

        await cancelacion.CancelAsync();

        var esperarEnvio = () => envio.WaitAsync(TimeSpan.FromSeconds(30));
        await esperarEnvio.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Reproduce en aislado el certificado REAL de dinahosting (dos SAN: el
    /// comodín compartido <c>*.correoseguro.dinaserver.com</c> y, además, el
    /// nombre exacto sin comodín — confirmado con <c>openssl x509 -text</c> el
    /// 2026-09-16), que nunca coincide con <c>mail.talveg.es</c>, el único
    /// host que resuelve por DNS. Sin esta validación por SAN,
    /// <c>System.Net.Mail.SmtpClient</c> (la implementación anterior) rechaza
    /// el certificado y el envío falla siempre, en producción incluida.
    ///
    /// <para>
    /// Revisión de Codex (P1): un test con un único SAN exacto no distingue
    /// "coincide por igualdad" de "coincide por comodín", y
    /// <see cref="SmtpEmailOptions.NombreCertificadoTls"/> configurado como
    /// <c>correoseguro.dinaserver.com</c> (sin comodín) nunca puede
    /// satisfacer la rama de comodín de <c>CoincideDominio</c> — un dominio
    /// pelado jamás es "más largo" que su propio sufijo con comodín. La
    /// aceptación real depende, hoy, de que el SAN exacto siga publicado
    /// junto al comodín; ver el test de rechazo justo debajo, que deja
    /// escrita esa dependencia en vez de darla por sentada.
    /// </para>
    /// </summary>
    [Fact]
    public void Certificado_real_con_comodin_y_nombre_exacto_se_acepta()
    {
        var config = new SmtpEmailOptions
        {
            Host = "mail.talveg.es",
            NombreCertificadoTls = "correoseguro.dinaserver.com",
        };

        using var certificado = CrearCertificadoConSan("*.correoseguro.dinaserver.com", "correoseguro.dinaserver.com");

        var aceptado = SmtpEmailService.ValidarCertificadoServidor(
            config, certificado, cadena: null, SslPolicyErrors.RemoteCertificateNameMismatch);

        aceptado.Should().BeTrue();
    }

    /// <summary>
    /// Documenta la fragilidad que señaló la revisión: un comodín nunca
    /// coincide con el dominio pelado que anuncia (correcto según RFC 6125 —
    /// <c>*.dominio</c> exige al menos una etiqueta debajo, nunca cero). Si
    /// dinahosting alguna vez publicara <b>solo</b> el comodín, sin el SAN
    /// exacto que hoy acompaña, el envío volvería a fallar en silencio salvo
    /// que se reconfigure <c>Smtp:NombreCertificadoTls</c> con una etiqueta
    /// real bajo el comodín (p. ej. <c>mail.correoseguro.dinaserver.com</c>).
    /// </summary>
    [Fact]
    public void Certificado_que_solo_trae_el_comodin_sin_el_nombre_exacto_se_rechaza()
    {
        var config = new SmtpEmailOptions
        {
            Host = "mail.talveg.es",
            NombreCertificadoTls = "correoseguro.dinaserver.com",
        };

        using var certificado = CrearCertificadoConSan("*.correoseguro.dinaserver.com");

        var aceptado = SmtpEmailService.ValidarCertificadoServidor(
            config, certificado, cadena: null, SslPolicyErrors.RemoteCertificateNameMismatch);

        aceptado.Should().BeFalse(
            "un comodín no cubre el dominio pelado que anuncia — la aceptación depende del SAN exacto, no del comodín");
    }

    [Fact]
    public void Certificado_cuyo_SAN_no_coincide_con_ningun_nombre_esperado_se_rechaza()
    {
        var config = new SmtpEmailOptions
        {
            Host = "mail.talveg.es",
            NombreCertificadoTls = "correoseguro.dinaserver.com",
        };

        using var certificado = CrearCertificadoConSan("otro-servidor.example.com");

        var aceptado = SmtpEmailService.ValidarCertificadoServidor(
            config, certificado, cadena: null, SslPolicyErrors.RemoteCertificateNameMismatch);

        aceptado.Should().BeFalse();
    }

    [Fact]
    public void Un_error_de_cadena_de_confianza_se_rechaza_aunque_el_nombre_coincida()
    {
        var config = new SmtpEmailOptions
        {
            Host = "mail.talveg.es",
            NombreCertificadoTls = "correoseguro.dinaserver.com",
        };

        using var certificado = CrearCertificadoConSan("correoseguro.dinaserver.com");

        var aceptado = SmtpEmailService.ValidarCertificadoServidor(
            config, certificado, cadena: null,
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors);

        aceptado.Should().BeFalse(
            "relajar la comprobación de nombre no puede convertirse en aceptar cualquier cadena de confianza rota");
    }

    private static X509Certificate2 CrearCertificadoConSan(params string[] nombresSan)
    {
        using var rsa = RSA.Create(2048);
        var solicitud = new CertificateRequest($"CN={nombresSan[0]}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var constructorSan = new SubjectAlternativeNameBuilder();
        foreach (var nombreSan in nombresSan) constructorSan.AddDnsName(nombreSan);
        solicitud.CertificateExtensions.Add(constructorSan.Build());

        return solicitud.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class LoggerEspia : ILogger<SmtpEmailService>
    {
        public List<string> Errores { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errores.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// Sistema de correo TALVEG: el envoltorio de marca lo aplica
/// <c>SmtpEmailService</c>, no cada llamador — estos tests fijan el
/// contrato de <c>EnvolverEnPlantillaDeMarca</c> para que un cambio futuro
/// no lo rompa en silencio.
///
/// <para>
/// Clase de nivel superior, no anidada en <see cref="SmtpEmailServiceTests"/>:
/// <c>scripts/repartir-clases-de-test.sh</c> reparte los bloques de CI
/// descubriendo clases por su <c>FullyQualifiedName</c>, y una clase anidada
/// aparece ahí como <c>Externa+Anidada</c> — el <c>+</c> rompe el regex de
/// reparto, que la confunde con el namespace y duplica la ejecución de la
/// clase externa en dos bloques (CI del PR #698, "Los bloques ejecutaron
/// 1241 tests de 1235").
/// </para>
/// </summary>
public class SmtpEmailServiceEnvolverEnPlantillaDeMarcaTests
{
    [Fact]
    public void Sin_UrlBasePublica_la_franja_de_marca_es_texto_no_imagen()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Transaccional, new SmtpEmailOptions());

        html.Should().NotContain("<img", "sin URL pública configurada no hay dónde alojar la imagen");
        html.Should().Contain("TALVEG");
    }

    /// <summary>
    /// Hasta noviembre de 2026, con <c>UrlBasePublica</c> la franja era una imagen
    /// (<c>/img/correo/franja-marca.png</c>). Con las imágenes de remitentes externos bloqueadas
    /// —lo habitual en muchas organizaciones— dejaba un hueco: ahora es texto siempre.
    /// </summary>
    [Fact]
    public void Con_UrlBasePublica_la_franja_de_marca_sigue_siendo_texto_no_imagen()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Transaccional,
            new SmtpEmailOptions { UrlBasePublica = "https://app.talveg.es" });

        html.Should().NotContain("<img");
        html.Should().NotContain("franja-marca.png");
        html.Should().Contain("letter-spacing:2.2px;\">TALVEG</div>");
    }

    [Fact]
    public void El_pie_de_seguridad_dice_que_no_se_puede_desactivar()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Seguridad,
            new SmtpEmailOptions { BuzonRemitente = "info@talveg.es" });

        html.Should().Contain("no se puede desactivar");
        html.Should().Contain("mailto:info@talveg.es");
    }

    [Fact]
    public void El_pie_informativo_explica_el_motivo_de_recibirlo()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Informativo, new SmtpEmailOptions());

        html.Should().Contain("responsabilidad de coordinación");
    }

    [Fact]
    public void El_pie_de_requerimiento_no_invita_a_responder_porque_el_correo_no_lleva_ReplyTo()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Requerimiento, new SmtpEmailOptions());

        html.Should().Contain("en nombre de quien te lo reclama");
        html.Should().NotContain("responder",
            "el correo sale con From = buzón de TALVEG y sin Reply-To: una respuesta no llegaría a quien reclama");
    }

    /// <summary>
    /// La otra mitad del test de #698, y el motivo por el que aquel decía
    /// "porque el correo no lleva ReplyTo" en vez de "nunca": con la decisión
    /// D3 la respuesta sí tiene a dónde ir —el Gestor CAE que reclama— y
    /// callarlo deja al destinatario sin saber que puede contestar.
    /// </summary>
    [Fact]
    public void El_pie_de_requerimiento_invita_a_responder_cuando_hay_ReplyTo()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Requerimiento, new SmtpEmailOptions(),
            responderA: "marta@arcosspa.example");

        html.Should().Contain("en nombre de quien te lo reclama");
        html.Should().Contain("Puedes responder a este mensaje: tu respuesta le llegará directamente a esa persona");
    }

    [Fact]
    public void El_pie_de_requerimiento_no_escribe_la_direccion_de_respuesta_en_el_cuerpo()
    {
        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", TipoAvisoCorreo.Requerimiento, new SmtpEmailOptions(),
            responderA: "marta@arcosspa.example");

        html.Should().NotContain(
            "marta@arcosspa.example",
            "la dirección ya viaja en la cabecera Reply-To; repetirla en el cuerpo solo añade un dato personal " +
            "más a un correo que sale fuera de la organización");
    }

    /// <summary>
    /// Un <c>Reply-To</c> que no invitara a responder sería tan inútil como
    /// no ponerlo: los dos tests de arriba y este describen la misma regla
    /// desde sus dos lados, y ninguno de los otros tipos de aviso la toca.
    /// </summary>
    [Theory]
    [InlineData(TipoAvisoCorreo.Informativo)]
    [InlineData(TipoAvisoCorreo.Transaccional)]
    public void Un_ReplyTo_no_cambia_el_pie_de_los_demas_tipos_de_aviso(TipoAvisoCorreo tipo)
    {
        var sinReplyTo = SmtpEmailService.EnvolverEnPlantillaDeMarca("<p>contenido</p>", tipo, new SmtpEmailOptions());
        var conReplyTo = SmtpEmailService.EnvolverEnPlantillaDeMarca(
            "<p>contenido</p>", tipo, new SmtpEmailOptions(), responderA: "marta@arcosspa.example");

        conReplyTo.Should().Be(sinReplyTo);
    }

    [Fact]
    public void El_contenido_del_llamador_llega_intacto_dentro_del_envoltorio()
    {
        const string cuerpo = "<h3>Título</h3><p>Un párrafo con <a href=\"https://x\">enlace</a>.</p>";

        var html = SmtpEmailService.EnvolverEnPlantillaDeMarca(cuerpo, TipoAvisoCorreo.Transaccional, new SmtpEmailOptions());

        html.Should().Contain(cuerpo, "el envoltorio no debe alterar lo que ya compone cada llamador");
    }
}

/// <summary>
/// El mensaje que de verdad sale por el hilo (decisión D3, 2026-09-19).
/// Comprueba las cabeceras sobre el <see cref="MimeMessage"/> construido, sin
/// abrir conexión SMTP: el servidor de pruebas no añadiría nada aquí — quien
/// decide qué cabeceras lleva el correo es
/// <c>SmtpEmailService.ConstruirMensaje</c>, y el envío posterior no las toca.
///
/// <para>
/// Clase de nivel superior por el mismo motivo que
/// <see cref="SmtpEmailServiceEnvolverEnPlantillaDeMarcaTests"/>: una clase
/// anidada rompe el regex de <c>scripts/repartir-clases-de-test.sh</c>.
/// </para>
/// </summary>
public class SmtpEmailServiceConstruirMensajeTests
{
    private static SmtpEmailOptions Opciones() => new()
    {
        Host = "mail.talveg.es",
        Puerto = 587,
        Usuario = "usuario",
        Contrasena = "contrasena",
        BuzonRemitente = "info@talveg.es",
    };

    [Fact]
    public void La_reclamacion_lleva_ReplyTo_al_Gestor_CAE_que_reclama()
    {
        var mensaje = SmtpEmailService.ConstruirMensaje(
            "contacto@refrielectric.example", "Documentación pendiente", "<p>Nos faltan los EPI.</p>",
            TipoAvisoCorreo.Requerimiento, "marta@arcosspa.example", Opciones(), NullLogger.Instance);

        mensaje.ReplyTo.Mailboxes.Should().ContainSingle()
            .Which.Address.Should().Be("marta@arcosspa.example");
    }

    [Fact]
    public void El_From_sigue_siendo_el_buzon_de_TALVEG_aunque_haya_ReplyTo()
    {
        var mensaje = SmtpEmailService.ConstruirMensaje(
            "contacto@refrielectric.example", "Documentación pendiente", "<p>Nos faltan los EPI.</p>",
            TipoAvisoCorreo.Requerimiento, "marta@arcosspa.example", Opciones(), NullLogger.Instance);

        mensaje.From.Mailboxes.Should().ContainSingle()
            .Which.Address.Should().Be(
                "info@talveg.es",
                "es el buzón con SPF y DKIM publicados: sustituirlo por el correo de una persona haría que su " +
                "dominio no autorizase a nuestro servidor");
    }

    [Fact]
    public void Sin_ReplyTo_el_mensaje_no_lleva_esa_cabecera()
    {
        var mensaje = SmtpEmailService.ConstruirMensaje(
            "contacto@refrielectric.example", "Documentación pendiente", "<p>Nos faltan los EPI.</p>",
            TipoAvisoCorreo.Requerimiento, null, Opciones(), NullLogger.Instance);

        mensaje.ReplyTo.Mailboxes.Should().BeEmpty();
        mensaje.From.Mailboxes.Should().ContainSingle().Which.Address.Should().Be("info@talveg.es");
    }

    /// <summary>
    /// El valor viene de un <c>ApplicationUser</c>, no de un formulario
    /// validado: si no es una dirección, el correo sale igual y sin
    /// <c>Reply-To</c>. Lo contrario —dejar escapar la excepción de
    /// <c>MailboxAddress.Parse</c>— convertiría un dato sucio en un fallo de
    /// la reclamación entera.
    /// </summary>
    [Theory]
    [InlineData("no-es-un-correo")]
    [InlineData("marta@")]
    [InlineData("@arcosspa.example")]
    [InlineData("   ")]
    public void Un_ReplyTo_mal_formado_no_tumba_el_envio_y_el_correo_sale_sin_el(string responderA)
    {
        var mensaje = SmtpEmailService.ConstruirMensaje(
            "contacto@refrielectric.example", "Documentación pendiente", "<p>Nos faltan los EPI.</p>",
            TipoAvisoCorreo.Requerimiento, responderA, Opciones(), NullLogger.Instance);

        mensaje.ReplyTo.Mailboxes.Should().BeEmpty();
        mensaje.HtmlBody.Should().NotContain(
            "Puedes responder a este mensaje",
            "sin Reply-To real el pie no puede prometer una respuesta que no llegaría a nadie");
    }

    [Fact]
    public void El_cuerpo_del_mensaje_con_ReplyTo_invita_a_responder()
    {
        var mensaje = SmtpEmailService.ConstruirMensaje(
            "contacto@refrielectric.example", "Documentación pendiente", "<p>Nos faltan los EPI.</p>",
            TipoAvisoCorreo.Requerimiento, "marta@arcosspa.example", Opciones(), NullLogger.Instance);

        mensaje.HtmlBody.Should().Contain("Puedes responder a este mensaje: tu respuesta le llegará directamente a esa persona");
        mensaje.TextBody.Should().Contain("Puedes responder a este mensaje: tu respuesta le llegará directamente a esa persona",
            "la parte de texto plano dice lo mismo que el HTML");
    }
}
