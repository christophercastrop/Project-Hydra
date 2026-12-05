using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Trabajadores.CotejoTitular;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Trabajadores;

/// <summary>
/// Cotejo determinista del titular (IN-1, reglas de OB-1): la clave es fecha de nacimiento más nombre; sin fecha leída
/// nunca coincide; la fecha manda sobre el nombre; ningún identificador entra en el cotejo.
/// </summary>
public class CotejoTitularTrabajadorTests
{
    private static readonly DateOnly Nacimiento = new(1985, 3, 14);

    private static Trabajador Trabajador(string nombre, string apellidos, DateOnly? nacimiento, string dni = "12345678Z") =>
        CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(Guid.NewGuid(), nombre, apellidos, dni, nacimiento);

    // --- Fecha de nacimiento ---

    [Fact]
    public void Sin_fecha_leida_nunca_coincide_aunque_el_nombre_case()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", "GARCIA LOPEZ", null, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.SinFechaNacimientoLeida));
    }

    [Fact]
    public void Homonimos_sin_fecha_leida_no_se_dan_por_la_misma_persona()
    {
        var uno = Trabajador("José", "Martínez Ruiz", new DateOnly(1970, 1, 1));
        var otro = Trabajador("José", "Martínez Ruiz", new DateOnly(1999, 9, 9));

        CotejoTitularTrabajador.Cotejar("JOSE", "MARTINEZ RUIZ", null, uno).Estado.Should().Be(EstadoCotejoTitular.NoCotejable);
        CotejoTitularTrabajador.Cotejar("JOSE", "MARTINEZ RUIZ", null, otro).Estado.Should().Be(EstadoCotejoTitular.NoCotejable);
    }

    [Fact]
    public void Homonimos_con_fecha_leida_solo_coincide_el_de_esa_fecha()
    {
        var uno = Trabajador("José", "Martínez Ruiz", new DateOnly(1970, 1, 1));
        var otro = Trabajador("José", "Martínez Ruiz", new DateOnly(1999, 9, 9));

        CotejoTitularTrabajador.Cotejar("JOSE", "MARTINEZ RUIZ", new DateOnly(1970, 1, 1), uno)
            .Should().Be(ResultadoCotejoTitular.Coincide);
        CotejoTitularTrabajador.Cotejar("JOSE", "MARTINEZ RUIZ", new DateOnly(1970, 1, 1), otro)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.FechaNacimiento));
    }

    [Fact]
    public void La_fecha_manda_si_difiere_no_coincide_en_fecha_aunque_el_nombre_case()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", "GARCIA LOPEZ", Nacimiento.AddDays(1), trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.FechaNacimiento));
    }

    [Fact]
    public void La_fecha_manda_tambien_sobre_un_nombre_ilegible()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("J.", null, Nacimiento.AddYears(-1), trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.FechaNacimiento));
    }

    [Fact]
    public void Un_Trabajador_sin_fecha_de_nacimiento_no_es_cotejable()
    {
        var trabajador = Trabajador("Juan", "García López", null);

        CotejoTitularTrabajador.Cotejar("JUAN", "GARCIA LOPEZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.TrabajadorSinDatosDeCotejo));
    }

    // --- Nombre ---

    [Fact]
    public void Misma_fecha_y_nombre_distinto_no_coincide_en_nombre()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("PEDRO", "SANCHEZ PEREZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Fact]
    public void Un_apellido_compartido_no_basta_si_el_nombre_de_pila_no_casa()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("PEDRO", "GARCIA LOPEZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Fact]
    public void El_nombre_de_pila_solo_no_basta_si_no_casa_ningun_apellido()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
        CotejoTitularTrabajador.Cotejar("JUAN", "PEREZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Theory]
    [InlineData("LOPEZ GARCIA")]          // orden de apellidos español invertido
    [InlineData("García-López")]          // con guion
    [InlineData("  garcía   lópez  ")]    // espacios múltiples y minúsculas con tilde
    [InlineData("GARCIA")]                // solo el primer apellido (documento extranjero)
    [InlineData("LOPEZ")]                 // solo el segundo
    public void Los_apellidos_casan_sin_importar_el_orden_ni_el_doble_apellido(string apellidosLeidos)
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void El_documento_con_dos_apellidos_casa_con_el_Trabajador_guardado_con_uno()
    {
        var trabajador = Trabajador("Juan", "García", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", "GARCIA LOPEZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void El_nombre_completo_en_un_solo_campo_casa_en_cualquier_orden()
    {
        var trabajador = Trabajador("Juan Carlos", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("GARCIA LOPEZ, JUAN CARLOS", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void Las_particulas_de_y_de_la_se_tratan_igual_en_los_dos_lados()
    {
        var trabajador = Trabajador("María del Carmen", "de la Fuente Ortiz", Nacimiento);

        CotejoTitularTrabajador.Cotejar("MARIA CARMEN", "FUENTE ORTIZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
        CotejoTitularTrabajador.Cotejar("Maria Del Carmen", "ORTIZ DE LA FUENTE", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Theory]
    [InlineData("Hans von Weizsäcker", "HANS WEIZSAECKER")]
    [InlineData("  maría-josé   ÑÚÑEZ ", "MARIA JOSE NUNEZ")]
    [InlineData("O'Brien", "OBRIEN")]
    [InlineData("Gruß de la Peña", "GRUSS PENA")]
    [InlineData("GRUẞ", "GRUSS")]                        // eszett mayúscula
    [InlineData("Müller", "MUELLER")]              // entrada ya descompuesta (NFD)
    [InlineData("Noël Zoë", "NOEL ZOE")]                 // la diéresis sobre otra letra que A, O o U se quita
    [InlineData("Łukasz Ćwik", "LUKASZ CWIK")]
    [InlineData("Søren Ærø Œuvre", "SOEREN AEROE OEUVRE")]
    [InlineData("Åsa", "AASA")]
    [InlineData("Oʼbrien", "OBRIEN")]                    // apóstrofo modificador U+02BC
    [InlineData("María de los Ángeles", "MARIA ANGELES")]
    public void El_normalizador_deja_mayusculas_sin_tildes_ni_particulas(string texto, string esperado) =>
        NormalizadorNombrePersona.Normalizar(texto).ToString().Should().Be(esperado);

    [Theory]
    [InlineData("Łukasz", "Nowak", "LUKASZ", "NOWAK")]
    [InlineData("Åsa", "Berg", "AASA", "BERG")]
    [InlineData("Åsa", "Berg", "ASA", "BERG")]
    [InlineData("Søren", "Ørsted", "SOEREN", "ORSTED")]
    public void Las_letras_que_FormD_no_descompone_casan_con_su_transliteracion(
        string nombre, string apellidos, string nombreLeido, string apellidosLeidos)
    {
        var trabajador = Trabajador(nombre, apellidos, Nacimiento);

        CotejoTitularTrabajador.Cotejar(nombreLeido, apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void Un_segundo_nombre_de_pila_leido_que_el_Trabajador_no_tiene_no_coincide()
    {
        // Gemelos con la misma fecha: José y José Luis.
        var trabajador = Trabajador("José", "Martínez Ruiz", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JOSE LUIS", "MARTINEZ RUIZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Fact]
    public void Un_segundo_nombre_de_pila_en_un_solo_campo_no_coincide_si_el_Trabajador_tiene_dos_apellidos()
    {
        // Mismos gemelos, con todo el nombre en un solo campo: la palabra de más no se puede tomar por el segundo
        // apellido, porque el Trabajador ya tiene los dos guardados.
        var trabajador = Trabajador("José", "Martínez Ruiz", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JOSE LUIS MARTINEZ RUIZ", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
        CotejoTitularTrabajador.Cotejar("MARTINEZ RUIZ JOSE LUIS", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
        CotejoTitularTrabajador.Cotejar("JOSE", "MARTINEZ RUIZ SOTO", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Fact]
    public void Una_palabra_de_mas_en_un_solo_campo_solo_vale_como_segundo_apellido_del_Trabajador_con_uno()
    {
        var trabajador = Trabajador("Juan", "García", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN GARCIA LOPEZ", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Theory]
    [InlineData("GARCIA LOPEZ", "JUAN")]
    [InlineData("GARCIA", "JUAN")]
    public void Nombre_y_apellidos_cambiados_de_campo_casan(string nombreLeido, string apellidosLeidos)
    {
        // Hay documentos que traen los dos campos al revés.
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar(nombreLeido, apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void Nombre_y_apellidos_cambiados_de_campo_no_casan_con_otra_persona()
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("GARCIA LOPEZ", "PEDRO", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Fact]
    public void Mas_de_una_palabra_de_mas_no_coincide()
    {
        var trabajador = Trabajador("Juan", "García", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", "PEREZ GARCIA SOTO", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
        CotejoTitularTrabajador.Cotejar("JUAN ANTONIO PEREZ GARCIA", null, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    // --- Casos alemanes ---

    [Theory]
    [InlineData("WEISS")]      // ß transliterada como en la zona legible por máquina
    [InlineData("Weiß")]
    public void La_eszett_casa_con_ss(string apellidosLeidos)
    {
        var trabajador = Trabajador("Hans", "Weiß", Nacimiento);

        CotejoTitularTrabajador.Cotejar("HANS", apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Theory]
    [InlineData("Jürgen", "Müller", "JUERGEN", "MUELLER")]   // transliterada
    [InlineData("Jürgen", "Müller", "JURGEN", "MULLER")]     // diéresis quitada
    [InlineData("Juergen", "Mueller", "JÜRGEN", "MÜLLER")]   // al revés: guardado transliterado, leído con diéresis
    [InlineData("Jurgen", "Muller", "Jürgen", "Müller")]     // guardado sin diéresis, leído con ella
    [InlineData("Björn", "Schäfer", "BJOERN", "SCHAFER")]    // mezcla de formas en el mismo nombre
    public void La_dieresis_casa_transliterada_y_sin_dieresis(
        string nombre, string apellidos, string nombreLeido, string apellidosLeidos)
    {
        var trabajador = Trabajador(nombre, apellidos, Nacimiento);

        CotejoTitularTrabajador.Cotejar(nombreLeido, apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void Las_dos_formas_sin_dieresis_no_casan_entre_si()
    {
        // Sin la letra original no se sabe si MUELLER es Müller o Mueller: no se inventa la equivalencia.
        var trabajador = Trabajador("Hans", "Mueller", Nacimiento);

        CotejoTitularTrabajador.Cotejar("HANS", "MULLER", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre));
    }

    [Theory]
    [InlineData("WEIZSAECKER", "HANS")]          // sin la partícula y en otro orden
    [InlineData("VON WEIZSAECKER", "HANS")]
    [InlineData("Hans von Weizsäcker", null)]   // todo en un campo
    public void La_particula_von_no_cuenta(string nombreLeido, string? apellidosLeidos)
    {
        var trabajador = Trabajador("Hans", "von Weizsäcker", Nacimiento);

        CotejoTitularTrabajador.Cotejar(nombreLeido, apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void La_particula_van_no_cuenta()
    {
        var trabajador = Trabajador("Pieter", "van Dijk", Nacimiento);

        CotejoTitularTrabajador.Cotejar("PIETER", "DIJK", Nacimiento, trabajador).Should().Be(ResultadoCotejoTitular.Coincide);
    }

    [Fact]
    public void El_doble_apellido_aleman_con_guion_casa_con_uno_solo_y_en_otro_orden()
    {
        var trabajador = Trabajador("Anna", "Schmidt-Köhler", Nacimiento);

        CotejoTitularTrabajador.Cotejar("ANNA", "KOEHLER SCHMIDT", Nacimiento, trabajador).Should().Be(ResultadoCotejoTitular.Coincide);
        CotejoTitularTrabajador.Cotejar("ANNA", "SCHMIDT", Nacimiento, trabajador).Should().Be(ResultadoCotejoTitular.Coincide);
    }

    // --- Nombre no cotejable ---

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("J.", "GARCIA LOPEZ")]       // inicial: ni se afirma ni se niega
    [InlineData("JUAN", "G. LOPEZ")]
    [InlineData("JU4N", "GARCIA")]          // dígitos: lectura dañada
    [InlineData("--", null)]
    [InlineData("JUAN", "DE")]              // solo una partícula en los apellidos leídos
    public void Un_nombre_leido_ilegible_o_con_iniciales_no_es_cotejable(string? nombreLeido, string? apellidosLeidos)
    {
        var trabajador = Trabajador("Juan", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar(nombreLeido, apellidosLeidos, Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.NombreLeidoIlegible));
    }

    [Fact]
    public void Un_Trabajador_guardado_con_iniciales_no_es_cotejable()
    {
        var trabajador = Trabajador("J.", "García López", Nacimiento);

        CotejoTitularTrabajador.Cotejar("JUAN", "GARCIA LOPEZ", Nacimiento, trabajador)
            .Should().Be(ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.TrabajadorSinDatosDeCotejo));
    }

    // --- Identificadores ---

    [Theory]
    [InlineData("12345678Z")]     // DNI
    [InlineData("X1234567L")]     // NIE
    [InlineData("C01X00T47")]     // documento extranjero, distinto del número personal que lleve el A1
    public void Ningun_identificador_entra_en_el_cotejo(string dni)
    {
        // La firma no recibe identificadores: el mismo titular leído da lo mismo con cualquier documento guardado.
        var trabajador = Trabajador("Hans", "Weiß", Nacimiento, dni);

        CotejoTitularTrabajador.Cotejar("HANS", "WEISS", Nacimiento, trabajador).Should().Be(ResultadoCotejoTitular.Coincide);
    }
}
