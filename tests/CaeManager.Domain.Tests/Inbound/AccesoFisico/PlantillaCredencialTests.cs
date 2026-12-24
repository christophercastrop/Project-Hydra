using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;

namespace CaeManager.Domain.Tests.Inbound.AccesoFisico;

public class PlantillaCredencialTests
{
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void La_plantilla_por_omision_lleva_solo_los_campos_fijos()
    {
        var plantilla = PlantillaCredencial.PorOmision();

        plantilla.CamposOpcionales.Should().BeEmpty();
        plantilla.TextoLibre.Should().BeNull();
        PlantillaCredencial.CamposFijos.Should().Equal("NombreTrabajador", "Puesto", "CodigoQr");
    }

    [Fact]
    public void La_lista_cerrada_tiene_exactamente_los_ocho_campos_de_la_maqueta()
    {
        Enum.GetNames<CampoOpcionalCredencial>().Should().Equal(
            "Foto", "EmpresaContratista", "CentrosAutorizados", "FechaValidez", "DocumentoIdentidadParcial",
            "LogotipoCliente", "TelefonoEmergenciasCentro", "TextoLibre");
    }

    [Theory]
    [InlineData("medic")]
    [InlineData("salud")]
    [InlineData("aptitud")]
    [InlineData("bloque")]
    [InlineData("motivo")]
    [InlineData("causa")]
    [InlineData("diagnos")]
    public void Ningun_campo_opcional_es_un_dato_medico_ni_el_motivo_de_un_bloqueo(string termino)
    {
        Enum.GetNames<CampoOpcionalCredencial>()
            .Should().NotContain(n => n.Contains(termino, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(99)]
    [InlineData(-1)]
    public void Rechaza_un_campo_fuera_de_la_lista_cerrada(int valor)
    {
        var accion = () => PlantillaCredencial.Crear([(CampoOpcionalCredencial)valor], null, Usuario, Ahora);

        accion.Should().Throw<InvalidOperationException>().WithMessage("*nunca datos médicos ni el motivo de un bloqueo*");
    }

    [Fact]
    public void Un_campo_fuera_de_la_lista_no_altera_la_configuracion_anterior()
    {
        var plantilla = PlantillaCredencial.Crear([CampoOpcionalCredencial.Foto], null, Usuario, Ahora);

        var accion = () => plantilla.Configurar(
            [CampoOpcionalCredencial.EmpresaContratista, (CampoOpcionalCredencial)42], null, Usuario, Ahora.AddDays(1));

        accion.Should().Throw<InvalidOperationException>();
        plantilla.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto);
        plantilla.ActualizadaEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void Guarda_los_campos_sin_repetir_y_en_el_orden_de_la_lista()
    {
        var plantilla = PlantillaCredencial.Crear(
            [CampoOpcionalCredencial.TelefonoEmergenciasCentro, CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.Foto],
            null, Usuario, Ahora);

        plantilla.CamposOpcionales.Should().Equal(
            CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TelefonoEmergenciasCentro);
        plantilla.ActualizadaPorUsuarioId.Should().Be(Usuario);
        plantilla.ActualizadaEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void El_texto_libre_solo_se_guarda_con_su_campo_activo()
    {
        var plantilla = PlantillaCredencial.Crear([CampoOpcionalCredencial.Foto], "Uso obligatorio de casco", Usuario, Ahora);

        plantilla.TextoLibre.Should().BeNull();
    }

    [Fact]
    public void El_texto_libre_activo_se_guarda_recortado()
    {
        var plantilla = PlantillaCredencial.Crear(
            [CampoOpcionalCredencial.TextoLibre], "  Uso obligatorio de casco  ", Usuario, Ahora);

        plantilla.TextoLibre.Should().Be("Uso obligatorio de casco");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void El_texto_libre_activo_no_puede_ir_vacio(string? texto)
    {
        var accion = () => PlantillaCredencial.Crear([CampoOpcionalCredencial.TextoLibre], texto, Usuario, Ahora);

        accion.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void El_texto_libre_admite_sesenta_caracteres_y_no_uno_mas()
    {
        var sesenta = new string('a', PlantillaCredencial.LongitudMaximaTextoLibre);

        PlantillaCredencial.Crear([CampoOpcionalCredencial.TextoLibre], sesenta, Usuario, Ahora)
            .TextoLibre.Should().HaveLength(60);
        var accion = () => PlantillaCredencial.Crear([CampoOpcionalCredencial.TextoLibre], sesenta + "a", Usuario, Ahora);
        accion.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("Casco\0")]
    [InlineData("Primera línea\nSegunda")]
    [InlineData("Con\ttabulador")]
    [InlineData("Casco\u2028obligatorio")]
    [InlineData("Casco\u2029obligatorio")]
    public void El_texto_libre_no_admite_controles_ni_separadores_de_linea_o_parrafo(string texto)
    {
        var plantilla = PlantillaCredencial.Crear(
            [CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TextoLibre], "Casco", Usuario, Ahora);
        var accion = () => plantilla.Configurar(
            [CampoOpcionalCredencial.TextoLibre], texto, Guid.NewGuid(), Ahora.AddHours(1));

        accion.Should().Throw<InvalidOperationException>().WithMessage("*sin caracteres de control*");
        plantilla.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TextoLibre);
        plantilla.TextoLibre.Should().Be("Casco");
        plantilla.ActualizadaPorUsuarioId.Should().Be(Usuario);
        plantilla.ActualizadaEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void Exige_el_usuario_que_configura()
    {
        var accion = () => PlantillaCredencial.Crear([], null, Guid.Empty, Ahora);

        accion.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void El_carne_es_azul_mientras_no_se_elige_color()
    {
        PlantillaCredencial.PorOmision().Color.Should().Be(ColorCarne.Azul);
        PlantillaCredencial.Crear([], null, Usuario, Ahora).Color.Should().Be(ColorCarne.Azul);
        Enum.GetNames<ColorCarne>().Should().Equal("Azul", "Petroleo", "Ciruela", "Pizarra", "Vino", "Cafe");
    }

    [Fact]
    public void Cambiar_el_color_no_toca_los_campos_y_configurar_los_campos_no_toca_el_color()
    {
        var plantilla = PlantillaCredencial.Crear([CampoOpcionalCredencial.TextoLibre], "Casco", Usuario, Ahora);
        var otro = Guid.NewGuid();

        plantilla.CambiarColor(ColorCarne.Ciruela, otro, Ahora.AddHours(1));

        plantilla.Color.Should().Be(ColorCarne.Ciruela);
        plantilla.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.TextoLibre);
        plantilla.TextoLibre.Should().Be("Casco");
        plantilla.ActualizadaPorUsuarioId.Should().Be(otro);
        plantilla.ActualizadaEnUtc.Should().Be(Ahora.AddHours(1));

        plantilla.Configurar([], null, Usuario, Ahora.AddHours(2));
        plantilla.Color.Should().Be(ColorCarne.Ciruela);
    }

    [Fact]
    public void Un_color_fuera_de_la_lista_o_sin_usuario_se_rechaza_y_deja_el_anterior()
    {
        var plantilla = PlantillaCredencial.Crear([], null, Usuario, Ahora);

        plantilla.Invoking(p => p.CambiarColor((ColorCarne)6, Usuario, Ahora)).Should().Throw<InvalidOperationException>();
        plantilla.Invoking(p => p.CambiarColor(ColorCarne.Vino, Guid.Empty, Ahora)).Should().Throw<InvalidOperationException>();

        plantilla.Color.Should().Be(ColorCarne.Azul);
    }

    [Fact]
    public void Configurar_sustituye_la_configuracion_entera()
    {
        var plantilla = PlantillaCredencial.Crear(
            [CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TextoLibre], "Casco", Usuario, Ahora);
        var otro = Guid.NewGuid();

        plantilla.Configurar([CampoOpcionalCredencial.FechaValidez], null, otro, Ahora.AddHours(1));

        plantilla.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.FechaValidez);
        plantilla.TextoLibre.Should().BeNull();
        plantilla.ActualizadaPorUsuarioId.Should().Be(otro);
        plantilla.ActualizadaEnUtc.Should().Be(Ahora.AddHours(1));
    }
}
