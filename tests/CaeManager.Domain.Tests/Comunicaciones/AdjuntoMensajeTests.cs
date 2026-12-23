using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Comunicaciones;

public class AdjuntoMensajeTests
{
    [Fact]
    public void Mensaje_agrega_un_adjunto_valido()
    {
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Saliente, CanalConversacion.Correo, "gestor@hydra.local", "<p>Adjunto el formato.</p>", DateTime.UtcNow);

        var adjunto = mensaje.AgregarAdjunto("formato-centro.pdf", "application/pdf", 12_345, "storage-key-1");

        mensaje.Adjuntos.Should().ContainSingle().Which.Should().BeSameAs(adjunto);
        adjunto.MensajeId.Should().Be(mensaje.Id);
        adjunto.NombreArchivo.Should().Be("formato-centro.pdf");
        adjunto.TipoContenido.Should().Be("application/pdf");
        adjunto.TamanoBytes.Should().Be(12_345);
        adjunto.ArchivoUrl.Should().Be("storage-key-1");
        adjunto.IsInline.Should().BeFalse("sin decirlo, un adjunto no es una imagen en línea");
    }

    [Fact]
    public void La_marca_de_imagen_en_linea_se_fija_al_crear_el_adjunto()
    {
        var mensaje = new Mensaje(Guid.NewGuid(), DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@ejemplo.test", "<p>Firma</p>", DateTime.UtcNow);

        var enLinea = mensaje.AgregarAdjunto("firma.png", "image/png", 2_048, "storage-key-2", isInline: true);
        var adjuntado = mensaje.AgregarAdjunto("dni.pdf", "application/pdf", 4_096, "storage-key-3");

        enLinea.IsInline.Should().BeTrue();
        adjuntado.IsInline.Should().BeFalse();
        new AdjuntoMensaje(mensaje.Id, "captura.png", "image/png", 10, "storage-key-4", isInline: true).IsInline.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rechaza_un_adjunto_sin_nombre_de_archivo(string nombreInvalido)
    {
        var accion = () => new AdjuntoMensaje(Guid.NewGuid(), nombreInvalido, "application/pdf", 100, "storage-key-1");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_nombre_que_supera_el_limite_se_sigue_rechazando_si_nadie_lo_acorta()
    {
        var accion = () => new AdjuntoMensaje(Guid.NewGuid(), new string('a', 257) + ".pdf", "application/pdf", 100, "storage-key-1");

        accion.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("informe.pdf")]
    [InlineData(" informe.pdf ")]
    [InlineData("sin extensión. Con un punto en medio del nombre y mucho texto detrás")]
    public void Un_nombre_que_cabe_no_se_toca(string nombre)
    {
        AdjuntoMensaje.NormalizarNombreArchivoRecibido(nombre).Should().Be(nombre);
    }

    [Fact]
    public void Un_nombre_en_el_limite_exacto_no_se_toca_y_con_uno_mas_pierde_solo_un_caracter()
    {
        var enElLimite = new string('a', 256) + ".pdf";

        AdjuntoMensaje.NormalizarNombreArchivoRecibido(enElLimite).Should().Be(enElLimite);
        AdjuntoMensaje.NormalizarNombreArchivoRecibido("a" + enElLimite).Should().Be(enElLimite);
    }

    [Fact]
    public void Un_nombre_que_solo_pasa_del_limite_por_los_espacios_de_los_extremos_no_pierde_nada_mas()
    {
        AdjuntoMensaje.NormalizarNombreArchivoRecibido("informe.pdf" + new string(' ', 300)).Should().Be("informe.pdf");
    }

    [Fact]
    public void Conserva_la_extension_mas_larga_admitida_y_descarta_la_que_la_pasa()
    {
        var admitida = "." + new string('x', NombreArchivoDefinitivo.LongitudMaximaExtension - 1);

        AdjuntoMensaje.NormalizarNombreArchivoRecibido(new string('a', 300) + admitida)
            .Should().HaveLength(AdjuntoMensaje.LongitudMaximaNombreArchivo).And.EndWith("a" + admitida);
        Path.GetExtension(AdjuntoMensaje.NormalizarNombreArchivoRecibido(new string('a', 300) + admitida + "x")).Should().BeEmpty();
    }

    /// <summary>En todos, cortar sin más por el carácter 260 dejaría un nombre acabado en «.pdf», que el original no declaraba.</summary>
    [Theory]
    [InlineData(".pdf", 'x', "")]
    [InlineData(".pdf", ' ', "z")]
    [InlineData(".pdf", '.', "")]
    [InlineData(".pdf/", 'x', "")]
    [InlineData(".pdf.", 'x', "")]
    public void Acortar_no_da_una_extension_que_el_nombre_recibido_no_tenia(string trozo, char relleno, string final)
    {
        var recibido = new string('a', 256) + trozo + new string(relleno, 100) + final;

        var acortado = AdjuntoMensaje.NormalizarNombreArchivoRecibido(recibido);

        acortado.Should().HaveLength(AdjuntoMensaje.LongitudMaximaNombreArchivo).And.EndWith("a_pdf");
        Path.GetExtension(acortado).Should().BeEmpty();
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData("")]
    public void Acortar_no_parte_un_par_sustituto(string extension)
    {
        // El emoji ocupa dos posiciones y la primera cae justo en la última que cabe: se quita entero.
        var antes = new string('a', AdjuntoMensaje.LongitudMaximaNombreArchivo - extension.Length - 1);

        AdjuntoMensaje.NormalizarNombreArchivoRecibido(antes + "😀" + new string('b', 50) + extension).Should().Be(antes + extension);
        AdjuntoMensaje.NormalizarNombreArchivoRecibido(antes[1..] + "😀" + new string('b', 50) + extension)
            .Should().Be(antes[1..] + "😀" + extension, "el par que cabe entero se conserva");
    }

    /// <summary>
    /// El almacén ignora los sufijos «.tmp-…» al sacar la extensión: quien acorta tiene que mirar la misma, o el corte se
    /// lleva el sufijo y deja a la vista una extensión que antes no contaba.
    /// </summary>
    [Theory]
    [InlineData(250, ".pdfxxxx.tmp-1", ".pdfxxxx")]
    [InlineData(300, ".pdfxxxx.tmp-1", ".pdfxxxx")]
    [InlineData(300, ".PDF.tmp-1.TMP-2", ".pdf")]
    [InlineData(256, ".pdf.tmp-1", ".pdf")]
    [InlineData(300, ".tmp-1", "")]
    [InlineData(256, ".pdf-y-mucho-texto-detras.tmp-1", "")]
    [InlineData(256, ".pdf .tmp-1", "")]
    public void Acortar_un_nombre_con_sufijos_temporales_deja_la_extension_que_ve_el_almacen_o_ninguna(
        int letras, string final, string extension)
    {
        var acortado = new AdjuntoMensaje(
            Guid.NewGuid(), AdjuntoMensaje.NormalizarNombreArchivoRecibido(new string('a', letras) + final), "application/pdf", 3, "clave").NombreArchivo;

        acortado.Length.Should().BeLessThanOrEqualTo(AdjuntoMensaje.LongitudMaximaNombreArchivo);
        NombreArchivoDefinitivo.Extension(acortado).Should().Be(extension);
        Path.GetExtension(acortado).ToLowerInvariant().Should().Be(extension, "al acortarlo no queda ningún sufijo temporal");
    }

    [Fact]
    public void Acortar_un_nombre_con_un_punto_lejano_no_convierte_el_resto_en_extension()
    {
        var acortado = AdjuntoMensaje.NormalizarNombreArchivoRecibido("a." + new string('x', 254) + ".pdf.tmp-1");

        acortado.Should().Be("a." + new string('x', 254) + ".pdf");
        NombreArchivoDefinitivo.Extension(acortado).Should().Be(".pdf");
    }

    [Fact]
    public void Un_nombre_que_es_solo_un_sufijo_temporal_larguisimo_no_queda_vacio()
    {
        AdjuntoMensaje.NormalizarNombreArchivoRecibido(".tmp-" + new string('x', 300))
            .Should().Be("_tmp-" + new string('x', AdjuntoMensaje.LongitudMaximaNombreArchivo - 5));
    }

    /// <summary>PostgreSQL no admite U+0000 en un texto: rechazaría el mensaje entero, no solo el adjunto.</summary>
    [Theory]
    [InlineData("infor\0me.pdf", "infor_me.pdf")]
    [InlineData("\0", "_")]
    [InlineData("informe.p\0df", "informe_p_df")]
    [InlineData("informe.pdf\0", "informe_pdf_")]
    [InlineData("informe.pdf.tm\0p-1", "informe_pdf_tm_p-1")]
    [InlineData("informe.pdf.tmp-\01", "informe.pdf.tmp-_1")]
    public void Un_caracter_nulo_se_sustituye_sin_dar_una_extension_que_el_nombre_recibido_no_tenia(string recibido, string esperado)
    {
        AdjuntoMensaje.NormalizarNombreArchivoRecibido(recibido).Should().Be(esperado);
    }

    [Fact]
    public void Un_caracter_nulo_en_un_nombre_que_ademas_no_cabe_tampoco_llega_al_guardado()
    {
        AdjuntoMensaje.NormalizarNombreArchivoRecibido("\0" + new string('a', 300) + ".pdf")
            .Should().Be("_" + new string('a', 255) + ".pdf");
        AdjuntoMensaje.NormalizarNombreArchivoRecibido(new string('a', 256) + ".pdf\0" + new string('b', 10))
            .Should().Be(new string('a', 256) + "_pdf");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("application/\0pdf")]
    public void Un_tipo_de_contenido_que_no_se_puede_guardar_pasa_al_de_un_archivo_desconocido(string? recibido)
    {
        AdjuntoMensaje.NormalizarTipoContenidoRecibido(recibido).Should().Be("application/octet-stream");
    }

    [Fact]
    public void El_tipo_de_contenido_que_cabe_se_conserva_y_el_que_no_cabe_no_se_recorta()
    {
        var enElLimite = "application/" + new string('x', AdjuntoMensaje.LongitudMaximaTipoContenido - 12);

        AdjuntoMensaje.NormalizarTipoContenidoRecibido(enElLimite).Should().Be(enElLimite);
        AdjuntoMensaje.NormalizarTipoContenidoRecibido(" application/pdf ").Should().Be("application/pdf");
        AdjuntoMensaje.NormalizarTipoContenidoRecibido(enElLimite + "x").Should().Be(AdjuntoMensaje.TipoContenidoPorDefecto);
    }

    [Fact]
    public void Rechaza_un_adjunto_sin_archivo_guardado()
    {
        var accion = () => new AdjuntoMensaje(Guid.NewGuid(), "formato.pdf", "application/pdf", 100, "");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_un_tamano_negativo()
    {
        var accion = () => new AdjuntoMensaje(Guid.NewGuid(), "formato.pdf", "application/pdf", -1, "storage-key-1");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_pertenecer_a_un_mensaje_vacio()
    {
        var accion = () => new AdjuntoMensaje(Guid.Empty, "formato.pdf", "application/pdf", 100, "storage-key-1");

        accion.Should().Throw<ArgumentException>();
    }

    private static AdjuntoMensaje Adjunto() => new(Guid.NewGuid(), "aptitud.pdf", "application/pdf", 10, "clave");

    [Fact]
    public void Nace_pendiente_y_sin_destino()
    {
        var adjunto = Adjunto();

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Pendiente);
        adjunto.DestinoTrabajadorId.Should().BeNull();
        adjunto.DestinoEmpresaId.Should().BeNull();
    }

    [Fact]
    public void El_destino_es_un_Trabajador_o_una_Empresa_y_se_puede_vaciar()
    {
        var adjunto = Adjunto();
        var trabajadorId = Guid.NewGuid();

        adjunto.FijarDestino(trabajadorId, null, Guid.NewGuid());
        adjunto.DestinoTrabajadorId.Should().Be(trabajadorId);

        adjunto.Invoking(a => a.FijarDestino(Guid.NewGuid(), Guid.NewGuid(), null)).Should().Throw<InvalidOperationException>();

        adjunto.FijarDestino(null, null, null);
        adjunto.DestinoTrabajadorId.Should().BeNull();
        adjunto.TipoDocumentoPropuestoId.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rechazar_exige_motivo(string motivo)
    {
        Adjunto().Invoking(a => a.Rechazar(motivo, Guid.NewGuid(), DateTime.UtcNow)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechazar_guarda_motivo_autor_y_fecha_y_reabrir_los_retira()
    {
        var adjunto = Adjunto();
        var usuarioId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;

        adjunto.Rechazar("  Caducado  ", usuarioId, ahora);

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Rechazado);
        adjunto.MotivoRechazo.Should().Be("Caducado");
        adjunto.ResueltoPorUsuarioId.Should().Be(usuarioId);
        adjunto.ResueltoEnUtc.Should().Be(ahora);

        adjunto.Reabrir();

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Pendiente);
        adjunto.MotivoRechazo.Should().BeNull();
        adjunto.ResueltoPorUsuarioId.Should().BeNull();
        adjunto.ResueltoEnUtc.Should().BeNull();
    }

    [Fact]
    public void Un_adjunto_resuelto_no_cambia_de_destino_ni_se_resuelve_otra_vez()
    {
        var adjunto = Adjunto();
        adjunto.Descartar(Guid.NewGuid(), DateTime.UtcNow);

        adjunto.Invoking(a => a.FijarDestino(Guid.NewGuid(), null, null)).Should().Throw<InvalidOperationException>();
        adjunto.Invoking(a => a.Rechazar("Motivo", Guid.NewGuid(), DateTime.UtcNow)).Should().Throw<InvalidOperationException>();
        adjunto.Invoking(a => a.MarcarAsignado(Guid.NewGuid(), null, DateTime.UtcNow)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Un_adjunto_asignado_apunta_a_su_Documento_y_no_se_reabre()
    {
        var adjunto = Adjunto();
        var documentoId = Guid.NewGuid();

        adjunto.MarcarAsignado(documentoId, null, DateTime.UtcNow);

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Asignado);
        adjunto.DocumentoId.Should().Be(documentoId);
        adjunto.Invoking(a => a.Reabrir()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Dividir_lo_resuelve_sin_apuntar_a_un_Documento_y_cierra_las_demas_salidas()
    {
        var adjunto = Adjunto();
        var usuarioId = Guid.NewGuid();
        var ahora = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);

        adjunto.MarcarDividido(usuarioId, ahora);

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Dividido);
        adjunto.EstaPendiente.Should().BeFalse();
        adjunto.DocumentoId.Should().BeNull();
        adjunto.ResueltoPorUsuarioId.Should().Be(usuarioId);
        adjunto.ResueltoEnUtc.Should().Be(ahora);
        adjunto.Invoking(a => a.MarcarDividido(usuarioId, ahora)).Should().Throw<InvalidOperationException>("dos divisiones duplicarían los Documentos");
        adjunto.Invoking(a => a.MarcarAsignado(Guid.NewGuid(), null, ahora)).Should().Throw<InvalidOperationException>();
        adjunto.Invoking(a => a.Reabrir()).Should().Throw<InvalidOperationException>("sus Documentos ya existen");
    }

    [Fact]
    public void Deshacer_una_division_lo_devuelve_a_pendiente_sin_rastro_de_la_resolucion()
    {
        var adjunto = Adjunto();
        adjunto.MarcarDividido(Guid.NewGuid(), DateTime.UtcNow);

        adjunto.DeshacerDivision();

        adjunto.EstaPendiente.Should().BeTrue();
        adjunto.ResueltoPorUsuarioId.Should().BeNull();
        adjunto.ResueltoEnUtc.Should().BeNull();
    }

    [Fact]
    public void Solo_se_deshace_la_division_de_un_adjunto_dividido()
    {
        var pendiente = Adjunto();
        var asignado = Adjunto();
        asignado.MarcarAsignado(Guid.NewGuid(), null, DateTime.UtcNow);

        pendiente.Invoking(a => a.DeshacerDivision()).Should().Throw<InvalidOperationException>();
        asignado.Invoking(a => a.DeshacerDivision()).Should().Throw<InvalidOperationException>();
    }
}