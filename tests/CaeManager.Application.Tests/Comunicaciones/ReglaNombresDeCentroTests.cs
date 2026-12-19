using CaeManager.Application.Comunicaciones.Deteccion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class ReglaNombresDeCentroTests
{
    private static CentroCandidatoVisitaDto Centro(string nombre, string[]? otros = null, string[]? noConfundir = null) =>
        new(Guid.NewGuid(), nombre, otros, noConfundir);

    // Las variantes vistas en la operación: apodo corto, municipio, grupo matriz, siglas y tres nombres a la vez.
    [Theory]
    [InlineData("El lunes entramos en Río Claro con dos técnicos.", "Río Claro")]
    [InlineData("Visita a VILLANUEVA el martes", "Villanueva")]
    [InlineData("Acceso en Grupo Ejemplo (planta 2)", "Grupo Ejemplo")]
    [InlineData("acceso a p.t.r. norte", "P.T.R. Norte")]
    [InlineData("acceso a P-T-R NORTE", "p t r norte")]
    public void Un_nombre_apuntado_que_solo_tiene_este_Centro_mantiene_la_propuesta(string correo, string alias)
    {
        var centro = Centro("UTE Tratamiento Ficticio", [alias, "Otro nombre más"]);

        ReglaNombresDeCentro.Confirmar(centro.Id, correo, [centro, Centro("Planta Sur")]).Should().Be(centro.Id);
    }

    [Fact]
    public void Un_nombre_que_tienen_dos_Centros_no_decide_por_ninguno()
    {
        var a = Centro("Planta A", ["Polígono Sur"]);
        var b = Centro("Planta B", ["polígono sur"]);

        ReglaNombresDeCentro.Confirmar(a.Id, "Entramos en el Poligono Sur", [a, b]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(b.Id, "Entramos en el Poligono Sur", [a, b]).Should().BeNull();
    }

    [Fact]
    public void Un_nombre_que_comparten_otros_dos_Centros_tampoco_deja_proponer_un_tercero()
    {
        var a = Centro("Planta A", ["Polígono Sur"]);
        var b = Centro("Planta B", ["Polígono Sur"]);
        var tercero = Centro("Planta C");

        ReglaNombresDeCentro.Confirmar(tercero.Id, "Entramos en el Polígono Sur", [a, b, tercero]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(tercero.Id, "Planta C, en el Polígono Sur", [a, b, tercero]).Should().Be(tercero.Id);
        ReglaNombresDeCentro.Confirmar(tercero.Id, "Entramos en la de siempre", [a, b, tercero]).Should().Be(tercero.Id, "control");
    }

    [Theory]
    [InlineData("A")]
    [InlineData("la")]
    public void Un_nombre_demasiado_corto_no_salva_la_propuesta_frente_al_parecido(string corto)
    {
        var norte = Centro("Planta Norte", [corto], noConfundir: ["Planta Norte II"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "Vamos a la Planta Norte II", [norte]).Should().BeNull();
    }

    [Fact]
    public void Un_nombre_oficial_corto_en_disputa_quita_la_propuesta_y_nunca_la_salva()
    {
        var t4 = Centro("T4");
        var sur = Centro("T4 Sur");
        var otroT4 = Centro("T4");

        ReglaNombresDeCentro.Confirmar(t4.Id, "Entramos en T4 Sur", [t4, sur]).Should().BeNull();
        var a1 = Centro("A1");
        ReglaNombresDeCentro.Confirmar(a1.Id, "Entramos en A1 Norte", [a1, Centro("A1 Norte")]).Should().BeNull();
        var a = Centro("A", noConfundir: ["Planta Norte II"]);
        ReglaNombresDeCentro.Confirmar(a.Id, "Vamos a Planta Norte II", [a]).Should().BeNull("la preposición no nombra al Centro «A»");
        ReglaNombresDeCentro.Confirmar(t4.Id, "Entramos en T4", [t4, otroT4]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(t4.Id, "Entramos en T4", [t4, sur]).Should().Be(t4.Id);
        ReglaNombresDeCentro.Confirmar(sur.Id, "Entramos en T4 Sur", [t4, sur]).Should().Be(sur.Id);
        ReglaNombresDeCentro.Confirmar(sur.Id, "Vamos a la de siempre", [Centro("A"), Centro("A"), sur]).Should().Be(sur.Id, "una «a» no es una mención");
    }

    [Fact]
    public void El_nombre_oficial_manda_sobre_un_no_confundir_que_dice_lo_mismo()
    {
        var centro = Centro("Río Claro", noConfundir: ["rio claro", "Río Claro Alto"]);

        ReglaNombresDeCentro.Confirmar(centro.Id, "Entramos en Río Claro", [centro]).Should().Be(centro.Id);
        ReglaNombresDeCentro.Confirmar(centro.Id, "Entramos en Río Claro Alto", [centro]).Should().BeNull("ese sigue siendo otro sitio");
    }

    [Fact]
    public void Se_detecta_el_nombre_apuntado_que_dice_la_IA_y_no_el_correo()
    {
        var centro = Centro("Planta Norte", ["Río Claro"], noConfundir: ["Monte Alto"]);

        ReglaNombresDeCentro.RevelaUnNombreApuntado("Visita a rio claro", "Entramos el lunes", [centro]).Should().BeTrue();
        ReglaNombresDeCentro.RevelaUnNombreApuntado("No es Monte Alto", "Entramos el lunes", [centro]).Should().BeTrue();
        ReglaNombresDeCentro.RevelaUnNombreApuntado("Visita a Río Claro", "Entramos en RIO CLARO", [centro]).Should().BeFalse();
        ReglaNombresDeCentro.RevelaUnNombreApuntado("Visita a Planta Norte", "Entramos el lunes", [centro]).Should().BeFalse();
        ReglaNombresDeCentro.RevelaUnNombreApuntado("Visita a Monte Alto", "Entramos el lunes", [centro, Centro("Monte Alto")])
            .Should().BeFalse("es el nombre oficial de otro candidato");
    }

    [Theory]
    [InlineData("Visita a PTR Norte", "Entramos el lunes", true)]
    [InlineData("Visita a P.T.R. Norte", "Entramos en PTR Norte", false)]
    [InlineData("Visita a PTR Nor", "Entramos el lunes", false)]
    public void Unas_siglas_con_puntos_o_sin_ellos_son_el_mismo_nombre(string resumen, string correo, bool revela) =>
        ReglaNombresDeCentro.RevelaUnNombreApuntado(resumen, correo, [Centro("Planta", ["P.T.R. Norte"])]).Should().Be(revela);

    [Fact]
    public void Un_nombre_compartido_junto_a_uno_que_es_solo_suyo_si_decide()
    {
        var a = Centro("Planta A", ["Polígono Sur"]);
        var b = Centro("Planta B", ["Polígono Sur"]);

        ReglaNombresDeCentro.Confirmar(a.Id, "Planta A, en el Polígono Sur", [a, b]).Should().Be(a.Id);
    }

    [Fact]
    public void El_alias_de_uno_que_es_el_nombre_oficial_de_otro_no_decide()
    {
        var a = Centro("Planta A", ["Zona Franca"]);
        var b = Centro("Zona Franca");

        ReglaNombresDeCentro.Confirmar(a.Id, "Visita a Zona Franca", [a, b]).Should().BeNull();
    }

    [Theory]
    [InlineData("El jueves vamos a Planta Norte II")]
    [InlineData("PLANTA NORTE II, planta norte-ii")]
    public void El_falso_parecido_no_elige_solo(string correo)
    {
        var norte = Centro("Planta Norte", noConfundir: ["Planta Norte II"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, correo, [norte]).Should().BeNull();
    }

    [Fact]
    public void Si_el_correo_nombra_al_Centro_y_tambien_al_parecido_la_propuesta_se_mantiene()
    {
        var norte = Centro("Planta Norte", noConfundir: ["Planta Norte II"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "A Planta Norte, no a Planta Norte II", [norte]).Should().Be(norte.Id);
    }

    [Fact]
    public void El_nombre_completo_del_Centro_no_es_el_parecido_mas_corto_que_contiene()
    {
        var segunda = Centro("Planta Norte II", noConfundir: ["Planta Norte"]);

        ReglaNombresDeCentro.Confirmar(segunda.Id, "Entramos en Planta Norte II", [segunda]).Should().Be(segunda.Id);
        ReglaNombresDeCentro.Confirmar(segunda.Id, "Entramos en Planta Norte", [segunda]).Should().BeNull();
    }

    [Fact]
    public void Un_nombre_compartido_no_decide_aunque_contenga_uno_que_es_solo_suyo()
    {
        var a = Centro("Zona Franca", ["Zona Franca Barcelona"]);
        var b = Centro("Nave ZF", ["Zona Franca Barcelona"]);

        ReglaNombresDeCentro.Confirmar(a.Id, "Visita a Zona Franca Barcelona", [a, b]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(a.Id, "Visita a Zona Franca", [a, b]).Should().Be(a.Id);
    }

    [Fact]
    public void El_nombre_mas_largo_de_otro_Centro_no_nombra_al_corto()
    {
        var norte = Centro("Planta Norte", ["Polígono Sur"]);
        var segunda = Centro("Planta Norte II", ["Polígono Sur"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "Planta Norte II, Polígono Sur", [norte, segunda]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(segunda.Id, "Planta Norte II, Polígono Sur", [norte, segunda]).Should().Be(segunda.Id);
    }

    [Fact]
    public void Un_parecido_que_solo_comparte_una_palabra_con_el_nombre_tambien_frena()
    {
        var norte = Centro("Planta Norte", noConfundir: ["Norte II"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "Entramos en Planta Norte II", [norte]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(norte.Id, "Entramos en Planta Norte", [norte]).Should().Be(norte.Id);
    }

    [Fact]
    public void Un_nombre_corto_dentro_de_otro_suyo_en_disputa_no_decide()
    {
        var norte = Centro("Planta Norte", ["Planta"], noConfundir: ["Norte II"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "Entramos en Planta Norte II", [norte]).Should().BeNull();
        ReglaNombresDeCentro.Confirmar(norte.Id, "A la Planta, no a Norte II", [norte]).Should().Be(norte.Id);
    }

    /// <summary>El correo llega en NFKC: «2ª» ya es «2a».</summary>
    [Fact]
    public void Un_parecido_con_ordinal_frena_tambien_con_el_texto_ya_preparado()
    {
        var planta = Centro("Planta", noConfundir: ["Planta 2ª Fase"]);

        ReglaNombresDeCentro.Confirmar(planta.Id, "Entramos en Planta 2a Fase", [planta]).Should().BeNull();
    }

    [Fact]
    public void Compara_palabras_enteras()
    {
        var norte = Centro("Planta Norte", noConfundir: ["Norte I"]);

        ReglaNombresDeCentro.Confirmar(norte.Id, "Entrada por la zona norte industrial", [norte]).Should().Be(norte.Id);
    }

    [Fact]
    public void Sin_nombres_apuntados_ni_coincidencias_no_cambia_lo_que_propuso_la_IA()
    {
        var norte = Centro("Planta Norte");

        ReglaNombresDeCentro.Confirmar(norte.Id, "Vamos a la planta de siempre", [norte, Centro("Planta Sur")]).Should().Be(norte.Id);
        ReglaNombresDeCentro.Confirmar(null, "Planta Norte", [norte]).Should().BeNull("la regla nunca pone un Centro");
        ReglaNombresDeCentro.Confirmar(Guid.NewGuid(), "Planta Norte", [norte]).Should().BeNull();
    }
}
