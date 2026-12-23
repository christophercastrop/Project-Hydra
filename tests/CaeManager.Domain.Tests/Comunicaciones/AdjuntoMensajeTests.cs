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
        AdjuntoMensaje.AcortarNombreArchivo(nombre).Should().Be(nombre);
    }

    [Fact]
    public void Un_nombre_en_el_limite_exacto_no_se_toca_y_con_uno_mas_pierde_solo_un_caracter()
    {
        var enElLimite = new string('a', 256) + ".pdf";

        AdjuntoMensaje.AcortarNombreArchivo(enElLimite).Should().Be(enElLimite);
        AdjuntoMensaje.AcortarNombreArchivo("a" + enElLimite).Should().Be(enElLimite);
    }

    [Fact]
    public void Un_nombre_que_solo_pasa_del_limite_por_los_espacios_de_los_extremos_no_pierde_nada_mas()
    {
        AdjuntoMensaje.AcortarNombreArchivo("informe.pdf" + new string(' ', 300)).Should().Be("informe.pdf");
    }

    [Fact]
    public void Conserva_la_extension_mas_larga_admitida_y_descarta_la_que_la_pasa()
    {
        var admitida = "." + new string('x', AdjuntoMensaje.LongitudMaximaExtensionConservada - 1);

        AdjuntoMensaje.AcortarNombreArchivo(new string('a', 300) + admitida)
            .Should().HaveLength(AdjuntoMensaje.LongitudMaximaNombreArchivo).And.EndWith("a" + admitida);
        Path.GetExtension(AdjuntoMensaje.AcortarNombreArchivo(new string('a', 300) + admitida + "x")).Should().BeEmpty();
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

        var acortado = AdjuntoMensaje.AcortarNombreArchivo(recibido);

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

        AdjuntoMensaje.AcortarNombreArchivo(antes + "😀" + new string('b', 50) + extension).Should().Be(antes + extension);
        AdjuntoMensaje.AcortarNombreArchivo(antes[1..] + "😀" + new string('b', 50) + extension)
            .Should().Be(antes[1..] + "😀" + extension, "el par que cabe entero se conserva");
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