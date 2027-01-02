using CaeManager.Domain.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Configuracion;

public class ParametroSistemaTests
{
    [Fact]
    public void La_tolerancia_mensual_se_conserva_al_cambiar_solo_los_umbrales()
    {
        var parametros = new ParametroSistema(30, 15);
        parametros.ToleranciaMensualDias.Should().Be(7);
        parametros.Actualizar(30, 15, 10);
        parametros.Actualizar(25, 10);
        parametros.ToleranciaMensualDias.Should().Be(10);

        var invalido = () => parametros.Actualizar(20, 7, -1);
        invalido.Should().Throw<ArgumentException>();
        parametros.UmbralAmbarDias.Should().Be(25);
        parametros.ToleranciaMensualDias.Should().Be(10);
    }

    [Fact]
    public void La_seguridad_de_acceso_nace_con_30_minutos_y_sin_exigir_segundo_factor()
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.MinutosInactividadSesion.Should().Be(30);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeFalse();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public void ActualizarSeguridadAcceso_admite_los_limites_del_rango(int minutos)
    {
        var parametros = new ParametroSistema(30, 15);

        parametros.ActualizarSeguridadAcceso(minutos, exigeSegundoFactorTodosLosPerfiles: true);

        parametros.MinutosInactividadSesion.Should().Be(minutos);
        parametros.ExigeSegundoFactorTodosLosPerfiles.Should().BeTrue();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(31)]
    [InlineData(480)]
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

    /// <summary>Una fila puede guardar un plazo de un máximo anterior: rige el máximo vigente.</summary>
    [Theory]
    [InlineData(5, 5)]
    [InlineData(29, 29)]
    [InlineData(30, 30)]
    [InlineData(31, 30)]
    [InlineData(480, 30)]
    public void El_plazo_guardado_rige_con_el_maximo_como_tope(int guardados, int vigentes) =>
        ParametroSistema.MinutosInactividadSesionVigentes(guardados).Should().Be(vigentes);

    /// <summary>
    /// #2294 (decisión del 2026-11-16): la generación de la política de la extensión nace en 0 y la entidad no la cambia
    /// nunca, ni al acortar el plazo: la sube la base, en una sola sentencia
    /// (<see cref="IParametroSistemaRepository.SubirGeneracionPoliticaExtensionSiAcortaAsync"/>). Una suma en memoria
    /// perdería subidas concurrentes y una copia rastreada anterior la bajaría al guardarse.
    /// </summary>
    [Fact]
    public void La_entidad_no_cambia_la_generacion_de_la_politica_de_la_extension()
    {
        var parametros = new ParametroSistema(30, 15);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "nace en 0");

        parametros.ActualizarSeguridadAcceso(10, exigeSegundoFactorTodosLosPerfiles: false);
        parametros.ActualizarSeguridadAcceso(5, exigeSegundoFactorTodosLosPerfiles: true);

        parametros.MinutosInactividadSesion.Should().Be(5);
        parametros.GeneracionPoliticaExtension.Should().Be(0, "ni acortar el plazo la sube en memoria");
        typeof(ParametroSistema).GetProperty(nameof(ParametroSistema.GeneracionPoliticaExtension))!.SetMethod!.IsPublic
            .Should().BeFalse("nadie fuera de la persistencia la escribe");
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
