using CaeManager.Domain.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Configuracion;

public class ParametroSistemaTests
{
    [Fact]
    public void La_seguridad_de_acceso_nace_con_30_minutos_y_sin_exigir_segundo_factor()
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.MinutosInactividadSesion.Should().Be(30);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeFalse();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(480)]
    public void ActualizarSeguridadAcceso_admite_los_limites_del_rango(int minutos)
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.ActualizarSeguridadAcceso(minutos, exigeSegundoFactorTodosLosPerfiles: true);

        parametros.MinutosInactividadSesion.Should().Be(minutos);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeTrue();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(481)]
    [InlineData(0)]
    public void ActualizarSeguridadAcceso_rechaza_lo_que_queda_fuera_del_rango(int minutos)
    {
        var parametros = new ParametroSistema(30, 15);

        var accion = () => parametros.ActualizarSeguridadAcceso(minutos, exigeSegundoFactorTodosLosPerfiles: true);

        accion.Should().Throw<ArgumentException>();
        parametros.MinutosInactividadSesion.Should().Be(30);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeFalse();
        parametros.GeneracionPoliticaExtension.Should().Be(0, "un ajuste rechazado no sube la generación");
    }

    /// <summary>
    /// #2294 (decisión del 2026-11-16): acortar el plazo de inactividad sube la generación de la política de la
    /// extensión; ampliarlo, dejarlo igual o cambiar solo el segundo factor no la sube, y nunca baja.
    /// </summary>
    [Fact]
    public void Acortar_el_plazo_de_inactividad_sube_la_generacion_de_la_politica_de_la_extension()
    {
        var parametros = new ParametroSistema(30, 15);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "nace en 0");

        parametros.ActualizarSeguridadAcceso(60, exigeSegundoFactorTodosLosPerfiles: false);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "ampliar el plazo no sube la generación");
        parametros.ActualizarSeguridadAcceso(60, exigeSegundoFactorTodosLosPerfiles: true);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "el mismo plazo con otro segundo factor no la sube");

        parametros.ActualizarSeguridadAcceso(59, exigeSegundoFactorTodosLosPerfiles: true);
        parametros.GeneracionPoliticaExtension.Should().Be(1, "acortar el plazo, aunque sea un minuto, la sube");
        parametros.MinutosInactividadSesion.Should().Be(59);

        parametros.ActualizarSeguridadAcceso(480, exigeSegundoFactorTodosLosPerfiles: true);
        parametros.GeneracionPoliticaExtension.Should().Be(1, "volver a ampliarlo no la baja");
        parametros.ActualizarSeguridadAcceso(5, exigeSegundoFactorTodosLosPerfiles: true);
        parametros.GeneracionPoliticaExtension.Should().Be(2);
    }

    [Fact]
    public void Subir_la_generacion_de_la_politica_de_la_extension_solo_suma()
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.SubirGeneracionPoliticaExtension();
        parametros.SubirGeneracionPoliticaExtension();

        parametros.GeneracionPoliticaExtension.Should().Be(2);
        parametros.MinutosInactividadSesion.Should().Be(30, "subir la generación no toca el ajuste");
    }

    [Fact]
    public void El_constructor_admite_valores_por_defecto_para_los_umbrales_de_visita()
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.HorasAvisoVisita.Should().Be(48);
        parametros.HorasCriticasVisita.Should().Be(24);
    }

    [Fact]
    public void ActualizarUmbralesVisita_rechaza_horas_criticas_mayores_o_iguales_que_las_de_aviso()
    {
        var parametros = new ParametroSistema(30, 15);

        var accion = () => parametros.ActualizarUmbralesVisita(horasAvisoVisita: 24, horasCriticasVisita: 24);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ActualizarUmbralesVisita_rechaza_horas_criticas_no_positivas()
    {
        var parametros = new ParametroSistema(30, 15);

        var accion = () => parametros.ActualizarUmbralesVisita(horasAvisoVisita: 48, horasCriticasVisita: 0);

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ActualizarUmbralesVisita_acepta_valores_validos()
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.ActualizarUmbralesVisita(horasAvisoVisita: 72, horasCriticasVisita: 12);

        parametros.HorasAvisoVisita.Should().Be(72);
        parametros.HorasCriticasVisita.Should().Be(12);
    }
}
