using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.DocumentosIa;

public class TrabajoAnalisisDocumentoTests
{
    private static TrabajoAnalisisDocumento CrearTrabajo() =>
        new(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.VerificacionIa);

    [Fact]
    public void Nace_pendiente_sin_intentos()
    {
        var trabajo = CrearTrabajo();

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(0);
        trabajo.IniciadoEnUtc.Should().BeNull();
        trabajo.CompletadoEnUtc.Should().BeNull();
    }

    [Fact]
    public void MarcarEnProceso_pasa_a_Procesando_y_registra_cuando_empezo()
    {
        var trabajo = CrearTrabajo();

        trabajo.MarcarEnProceso();

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Procesando);
        trabajo.IniciadoEnUtc.Should().NotBeNull();
    }

    [Fact]
    public void MarcarCompletado_pasa_a_Completado_y_registra_cuando_termino()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.MarcarCompletado();

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        trabajo.CompletadoEnUtc.Should().NotBeNull();
    }

    [Fact]
    public void MarcarDescartado_pasa_a_Descartado_con_su_motivo_sin_gastar_un_intento()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.MarcarDescartado("Un usuario decidió el Documento a mano.");

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Descartado);
        trabajo.MotivoDescarte.Should().Be("Un usuario decidió el Documento a mano.");
        trabajo.CompletadoEnUtc.Should().NotBeNull();
        trabajo.Intentos.Should().Be(0, "un descarte no es un fallo");
    }

    [Fact]
    public void MarcarDescartado_exige_motivo()
    {
        var trabajo = CrearTrabajo();

        var descartar = () => trabajo.MarcarDescartado(" ");

        descartar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Guarda_la_version_del_Documento_con_la_que_se_encolo()
    {
        var version = Guid.NewGuid();

        new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa, version)
            .VersionDocumentoEncolada.Should().Be(version);
    }

    [Fact]
    public void Un_fallo_por_debajo_del_maximo_de_intentos_vuelve_a_Pendiente_para_reintentar()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.RegistrarFallo("Timeout llamando al proveedor de IA.");

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente, "todavía no se alcanzó TrabajoAnalisisDocumento.MaximoIntentos");
        trabajo.Intentos.Should().Be(1);
        trabajo.UltimoError.Should().Be("Timeout llamando al proveedor de IA.");
        trabajo.IniciadoEnUtc.Should().BeNull("vuelve a estar disponible para que el procesador lo reclame de cero");
    }

    [Fact]
    public void Tras_agotar_el_maximo_de_intentos_el_trabajo_queda_definitivamente_fallido()
    {
        var trabajo = CrearTrabajo();

        for (var intento = 1; intento < TrabajoAnalisisDocumento.MaximoIntentos; intento++)
        {
            trabajo.RegistrarFallo($"Fallo número {intento}.");
            trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        }

        trabajo.RegistrarFallo("Fallo definitivo.");

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
        trabajo.Intentos.Should().Be(TrabajoAnalisisDocumento.MaximoIntentos);
    }

    [Fact]
    public void Un_error_mas_largo_que_el_maximo_se_trunca_sin_reventar()
    {
        var trabajo = CrearTrabajo();

        trabajo.RegistrarFallo(new string('x', TrabajoAnalisisDocumento.LongitudMaximaError + 500));

        trabajo.UltimoError.Should().HaveLength(TrabajoAnalisisDocumento.LongitudMaximaError);
    }

    [Fact]
    public void RegistrarFalloDefinitivo_pasa_a_Fallido_de_inmediato_sin_agotar_los_intentos()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.RegistrarFalloDefinitivo("El archivo del Documento ya no existe.");

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido, "no tiene sentido reintentar algo que no puede cambiar de resultado");
        trabajo.Intentos.Should().Be(1, "muy por debajo de MaximoIntentos — el salto a Fallido es explícito, no por agotamiento");
        trabajo.UltimoError.Should().Be("El archivo del Documento ya no existe.");
        trabajo.IniciadoEnUtc.Should().BeNull();
    }

    [Fact]
    public void Volver_a_pedir_uno_fallido_lo_deja_como_recien_encolado_por_quien_lo_pide()
    {
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.DeteccionTrabajadores);
        for (var i = 0; i < TrabajoAnalisisDocumento.MaximoIntentos; i++)
            trabajo.RegistrarFallo("Error");
        var quienLoPide = Guid.NewGuid();
        var antes = DateTime.UtcNow;

        trabajo.VolverAPedir(quienLoPide);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.UsuarioSolicitanteId.Should().Be(quienLoPide);
        trabajo.Intentos.Should().Be(0, "recupera todos sus intentos");
        trabajo.UltimoError.Should().BeNull();
        trabajo.SiguienteIntentoEnUtc.Should().BeNull("es candidato inmediato");
        trabajo.CreadoEnUtc.Should().BeOnOrAfter(antes, "no lleva esperando desde la primera vez");
    }

    [Fact]
    public void Solo_se_vuelve_a_pedir_uno_fallido()
    {
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.DeteccionTrabajadores);

        trabajo.Invoking(t => t.VolverAPedir(Guid.NewGuid())).Should().Throw<InvalidOperationException>();
        trabajo.MarcarEnProceso();
        trabajo.Invoking(t => t.VolverAPedir(Guid.NewGuid())).Should().Throw<InvalidOperationException>();
        trabajo.MarcarCompletado();
        trabajo.Invoking(t => t.VolverAPedir(Guid.NewGuid())).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void RecuperarSiEstancado_no_hace_nada_si_el_trabajo_no_esta_Procesando()
    {
        var trabajo = CrearTrabajo();

        trabajo.RecuperarSiEstancado(TimeSpan.FromMinutes(15), DateTime.UtcNow.AddHours(1));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
    }

    [Fact]
    public void RecuperarSiEstancado_no_hace_nada_si_todavia_no_paso_el_umbral()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.RecuperarSiEstancado(TimeSpan.FromMinutes(15), trabajo.IniciadoEnUtc!.Value.AddMinutes(5));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Procesando, "todavía no pasó el umbral de 15 minutos");
    }

    [Fact]
    public void RecuperarSiEstancado_pasado_el_umbral_lo_devuelve_a_Pendiente_como_un_fallo_mas()
    {
        var trabajo = CrearTrabajo();
        trabajo.MarcarEnProceso();

        trabajo.RecuperarSiEstancado(TimeSpan.FromMinutes(15), trabajo.IniciadoEnUtc!.Value.AddMinutes(20));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(1, "cuenta como un intento fallido más, para no reintentar una caída en bucle infinito");
    }

    [Fact]
    public void RecuperarSiEstancado_repetido_puede_agotar_los_intentos_hasta_Fallido()
    {
        var trabajo = CrearTrabajo();

        for (var vez = 1; vez < TrabajoAnalisisDocumento.MaximoIntentos; vez++)
        {
            trabajo.MarcarEnProceso();
            trabajo.RecuperarSiEstancado(TimeSpan.FromMinutes(15), trabajo.IniciadoEnUtc!.Value.AddMinutes(20));
        }

        trabajo.MarcarEnProceso();
        trabajo.RecuperarSiEstancado(TimeSpan.FromMinutes(15), trabajo.IniciadoEnUtc!.Value.AddMinutes(20));

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido, "caerse a mitad de análisis repetidamente no puede reintentar para siempre");
    }

    [Fact]
    public void Aplazar_lo_deja_pendiente_hasta_esa_hora_sin_gastar_un_intento()
    {
        var trabajo = CrearTrabajo();
        trabajo.DisponibleDesdeUtc.Should().Be(trabajo.CreadoEnUtc);
        trabajo.MarcarEnProceso();
        var hasta = DateTime.UtcNow.AddHours(1);

        trabajo.Aplazar(hasta);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(0);
        trabajo.IniciadoEnUtc.Should().BeNull();
        trabajo.SiguienteIntentoEnUtc.Should().Be(hasta);
        trabajo.DisponibleDesdeUtc.Should().Be(hasta);
        trabajo.Invoking(t => t.Aplazar(hasta)).Should().Throw<InvalidOperationException>("ya no está en curso");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Devolverlo_por_un_apagado_conserva_desde_cuando_estaba_disponible(bool aplazado)
    {
        var trabajo = CrearTrabajo();
        if (aplazado)
        {
            trabajo.MarcarEnProceso();
            trabajo.Aplazar(DateTime.UtcNow.AddMinutes(-1));
        }
        var disponibleDesde = trabajo.DisponibleDesdeUtc;
        trabajo.MarcarEnProceso();

        trabajo.DevolverAPendienteTrasCancelacion();

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.DisponibleDesdeUtc.Should().Be(disponibleDesde, "la hora de espera no es tiempo de cola");
        trabajo.Intentos.Should().Be(0);
    }

    [Fact]
    public void Devolverlo_por_un_apagado_no_lo_hace_esperar_a_una_hora_futura()
    {
        var trabajo = CrearTrabajo();
        trabajo.RegistrarFallo("primero");
        trabajo.SiguienteIntentoEnUtc.Should().BeAfter(DateTime.UtcNow, "control: espera entre reintentos");
        trabajo.MarcarEnProceso();

        trabajo.DevolverAPendienteTrasCancelacion();

        trabajo.DisponibleDesdeUtc.Should().BeOnOrBefore(DateTime.UtcNow);
        trabajo.Intentos.Should().Be(1);
    }
}
