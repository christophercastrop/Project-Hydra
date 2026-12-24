using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class ConfiguracionInboundTenantTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Por_omision_todas_las_cadenas_estan_apagadas_y_el_alta_por_CIF_pide_aceptacion_con_version_0()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();

        foreach (var cadena in Enum.GetValues<CadenaInbound>())
            configuracion.ModoDe(cadena).Should().Be(ModoCadena.Apagada, $"{cadena} no existe aún como reacción en main");
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion, "DECISION_LOG 2026-11-24: desactivado por defecto");
        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();
    }

    [Fact]
    public void Las_cadenas_son_las_diez_del_plan_con_su_numero()
    {
        Enum.GetValues<CadenaInbound>().Select(c => (int)c).Should().Equal(Enumerable.Range(1, 10));
        CambioConfiguracionInbound.CodigosDeAjuste.Should().Equal(
            "C-1", "C-2", "C-3", "C-4", "C-5", "C-6", "C-7", "C-8", "C-9", "C-10", "AltaPorCif", "AltaSubcontratacion",
            "PlazoRegistrosAccesoDias", "RechazoNoVisualizables");
        CambioConfiguracionInbound.CodigosDeAjuste.Should()
            .OnlyContain(c => c.Length <= CambioConfiguracionInbound.LongitudMaximaAjuste, "el código cabe en su columna");
        Enum.GetNames<ModoCadena>().Should().Equal("Apagada", "SoloProponer", "Activa");
    }

    [Fact]
    public void El_plazo_de_entradas_y_salidas_es_opcional_y_no_admite_cero_ni_valores_negativos()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.PlazoRegistrosAccesoDias.Should().BeNull();
        configuracion.CambiarPlazoRegistrosAcceso(null, Usuario, Ahora).Should().BeFalse();
        foreach (var dias in new[] { -1, 0 })
            FluentActions.Invoking(() => configuracion.CambiarPlazoRegistrosAcceso(dias, Usuario, Ahora))
                .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => configuracion.CambiarPlazoRegistrosAcceso(90, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();
        configuracion.Historial.Should().BeEmpty();
        configuracion.CambiarPlazoRegistrosAcceso(90, Usuario, Ahora).Should().BeTrue();
        configuracion.CambiarPlazoRegistrosAcceso(90, Usuario, Ahora).Should().BeFalse();
        var cambio = configuracion.Historial.Single();
        cambio.Ajuste.Should().Be("PlazoRegistrosAccesoDias");
        cambio.ValorAnterior.Should().Be("SinConfigurar");
        cambio.ValorNuevo.Should().Be("90");
    }

    [Fact]
    public void El_rechazo_de_no_visualizables_nace_desactivado_y_solo_un_cambio_efectivo_deja_historial()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeFalse();
        configuracion.CambiarRechazoNoVisualizables(false, Usuario, Ahora).Should().BeFalse();
        FluentActions.Invoking(() => configuracion.CambiarRechazoNoVisualizables(true, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => configuracion.CambiarRechazoNoVisualizables(true, Usuario, DateTime.SpecifyKind(Ahora, DateTimeKind.Local)))
            .Should().Throw<ArgumentException>();
        configuracion.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeFalse();
        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();

        configuracion.CambiarRechazoNoVisualizables(true, Usuario, Ahora).Should().BeTrue();
        configuracion.CambiarRechazoNoVisualizables(true, Usuario, Ahora).Should().BeFalse();
        configuracion.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeTrue();
        configuracion.NumeroVersion.Should().Be(1);
        var cambio = configuracion.Historial.Single();
        cambio.Ajuste.Should().Be("RechazoNoVisualizables");
        cambio.ValorAnterior.Should().Be("Desactivado");
        cambio.ValorNuevo.Should().Be("Activado");
        cambio.CambiadoPorUsuarioId.Should().Be(Usuario);

        configuracion.CambiarRechazoNoVisualizables(false, Usuario, Ahora).Should().BeTrue();
        configuracion.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeFalse();
        configuracion.NumeroVersion.Should().Be(2);
    }

    [Fact]
    public void La_subcontratacion_exige_confirmacion_por_omision_y_su_cambio_no_altera_el_alta_por_CIF()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.AltaSubcontratacion.Should().Be(ModoAltaSubcontratacion.RequiereConfirmacion);
        configuracion.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.RequiereConfirmacion, Usuario, Ahora).Should().BeFalse();
        FluentActions.Invoking(() => configuracion.CambiarAltaSubcontratacion((ModoAltaSubcontratacion)99, Usuario, Ahora))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => configuracion.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.Directa, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();
        configuracion.NumeroVersion.Should().Be(0);
        configuracion.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.Directa, Usuario, Ahora).Should().BeTrue();
        configuracion.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.Directa, Usuario, Ahora).Should().BeFalse();
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        configuracion.NumeroVersion.Should().Be(1);
        var cambio = configuracion.Historial.Single();
        cambio.Ajuste.Should().Be("AltaSubcontratacion");
        cambio.ValorAnterior.Should().Be("RequiereConfirmacion");
        cambio.ValorNuevo.Should().Be("Directa");
        cambio.CambiadoPorUsuarioId.Should().Be(Usuario);
    }

    [Theory]
    [InlineData(CadenaInbound.DocumentoCaducado)]
    [InlineData(CadenaInbound.ContratoFinalizado)]
    [InlineData(CadenaInbound.NuevaVersionInformacionCentro)]
    [InlineData(CadenaInbound.AltaDeSujeto)]
    [InlineData(CadenaInbound.AccidenteOParalizacion)]
    [InlineData(CadenaInbound.PermisoDeTrabajoAbierto)]
    [InlineData(CadenaInbound.CambioDeActividadOCentro)]
    [InlineData(CadenaInbound.RequisitoQueBloqueaPagoIncumplido)]
    [InlineData(CadenaInbound.SlaDeValidacionRoto)]
    [InlineData(CadenaInbound.CierreDelDia)]
    public void Cambiar_el_modo_de_una_cadena_toca_solo_esa_cadena_sube_la_version_y_deja_historial(CadenaInbound cadena)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();

        configuracion.CambiarModo(cadena, ModoCadena.SoloProponer, Usuario, Ahora).Should().BeTrue();

        foreach (var otra in Enum.GetValues<CadenaInbound>())
            configuracion.ModoDe(otra).Should().Be(otra == cadena ? ModoCadena.SoloProponer : ModoCadena.Apagada, otra.ToString());
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        configuracion.NumeroVersion.Should().Be(1);
        var cambio = configuracion.Historial.Should().ContainSingle().Subject;
        cambio.ConfiguracionInboundTenantId.Should().Be(configuracion.Id);
        cambio.VersionAnterior.Should().Be(0);
        cambio.VersionNueva.Should().Be(1);
        cambio.Ajuste.Should().Be($"C-{(int)cadena}");
        cambio.ValorAnterior.Should().Be("Apagada");
        cambio.ValorNuevo.Should().Be("SoloProponer");
        cambio.CambiadoPorUsuarioId.Should().Be(Usuario);
        cambio.CambiadoEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void Cada_cambio_efectivo_sube_una_version_y_deja_una_fila_encadenada()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var otro = Guid.NewGuid();

        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, Usuario, Ahora);
        configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, otro, Ahora.AddMinutes(1));
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Usuario, Ahora.AddMinutes(2));

        configuracion.NumeroVersion.Should().Be(3);
        configuracion.ModoDocumentoCaducado.Should().Be(ModoCadena.Activa);
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.Automatica);
        configuracion.Historial.Select(h => (h.VersionAnterior, h.VersionNueva, h.Ajuste, h.ValorAnterior, h.ValorNuevo))
            .Should().Equal(
                (0, 1, "C-1", "Apagada", "SoloProponer"),
                (1, 2, "AltaPorCif", "ConAceptacion", "Automatica"),
                (2, 3, "C-1", "SoloProponer", "Activa"));
        configuracion.Historial[1].CambiadoPorUsuarioId.Should().Be(otro);
    }

    [Fact]
    public void Poner_el_valor_que_ya_tenia_no_sube_la_version_ni_deja_historial()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();

        configuracion.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Apagada, Usuario, Ahora).Should().BeFalse();
        configuracion.CambiarAltaPorCif(ModoAltaPorCif.ConAceptacion, Usuario, Ahora).Should().BeFalse();

        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();
    }

    [Fact]
    public void La_version_maxima_admite_repetir_el_valor_pero_no_cambia_ajustes_ni_historial()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        typeof(ConfiguracionInboundTenant).GetProperty(nameof(ConfiguracionInboundTenant.NumeroVersion))!
            .SetValue(configuracion, int.MaxValue - 1);
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, Usuario, Ahora);
        var ultimo = configuracion.Historial.Single();

        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, Usuario, Ahora).Should().BeFalse();
        configuracion.CambiarAltaPorCif(ModoAltaPorCif.ConAceptacion, Usuario, Ahora).Should().BeFalse();
        FluentActions.Invoking(() => configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Usuario, Ahora))
            .Should().Throw<OverflowException>();
        FluentActions.Invoking(() => configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, Usuario, Ahora))
            .Should().Throw<OverflowException>();

        configuracion.ModoDocumentoCaducado.Should().Be(ModoCadena.SoloProponer);
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        configuracion.NumeroVersion.Should().Be(int.MaxValue);
        configuracion.Historial.Should().Equal(ultimo);
    }

    [Fact]
    public void Sin_usuario_no_cambia_nada()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();

        FluentActions.Invoking(() => configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();

        configuracion.ModoDocumentoCaducado.Should().Be(ModoCadena.Apagada);
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();
    }

    [Fact]
    public void Cada_cadena_tiene_su_propiedad_Modo_con_su_nombre_que_es_la_columna_de_la_base()
    {
        foreach (var cadena in Enum.GetValues<CadenaInbound>())
        {
            var propiedad = typeof(ConfiguracionInboundTenant).GetProperty($"Modo{cadena}");
            propiedad.Should().NotBeNull($"la columna Modo{cadena} de ConfiguracionesInboundTenant");
            propiedad!.PropertyType.Should().Be<ModoCadena>();

            var configuracion = ConfiguracionInboundTenant.PorOmision();
            configuracion.CambiarModo(cadena, ModoCadena.Activa, Usuario, Ahora);
            propiedad.GetValue(configuracion).Should().Be(ModoCadena.Activa, cadena.ToString());
        }
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Un_instante_que_no_es_UTC_se_rechaza_sin_cambiar_nada(DateTimeKind tipo)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var instante = DateTime.SpecifyKind(Ahora, tipo);

        FluentActions.Invoking(() => configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Usuario, instante))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => configuracion.CambiarAltaPorCif(ModoAltaPorCif.Automatica, Usuario, instante))
            .Should().Throw<ArgumentException>();

        configuracion.ModoDocumentoCaducado.Should().Be(ModoCadena.Apagada);
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();
    }

    [Fact]
    public void Una_cadena_o_un_modo_fuera_de_la_lista_se_rechazan_sin_cambiar_nada()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();

        FluentActions.Invoking(() => configuracion.CambiarModo((CadenaInbound)11, ModoCadena.Activa, Usuario, Ahora))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => configuracion.CambiarModo((CadenaInbound)0, ModoCadena.Activa, Usuario, Ahora))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, (ModoCadena)3, Usuario, Ahora))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => configuracion.CambiarAltaPorCif((ModoAltaPorCif)2, Usuario, Ahora))
            .Should().Throw<ArgumentOutOfRangeException>();

        configuracion.NumeroVersion.Should().Be(0);
        configuracion.Historial.Should().BeEmpty();
    }
}
