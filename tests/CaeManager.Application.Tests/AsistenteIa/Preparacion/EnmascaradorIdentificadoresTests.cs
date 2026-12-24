using CaeManager.Application.AsistenteIa.Preparacion;
using CaeManager.Domain.Common;
using FluentAssertions;

namespace CaeManager.Application.Tests.AsistenteIa.Preparacion;

/// <summary>
/// Lo que se fija aquí es qué sale de TALVEG hacia el proveedor de IA. Un
/// identificador que se escape no da ningún error en ningún sitio: por eso cada
/// formato tiene su caso, y cada cosa que no debe enmascararse también.
/// Todos los datos son inventados.
/// </summary>
public class EnmascaradorIdentificadoresTests
{
    [Fact]
    public void La_orden_del_propietario_sale_sin_el_DNI_pero_con_la_empresa_el_centro_y_las_fechas()
    {
        const string orden = "Dar de alta a trabajador juan perez DNI 1233443F que entrará a hacer un " +
                             "mantenimiento el 18 de 09 hasta el 30 del 09 en Churros Mi Fritura SL en el " +
                             "centro Frituritas Valencia";

        var r = EnmascaradorIdentificadores.Enmascarar(orden);

        r.Texto.Should().NotContain("1233443");
        r.Texto.Should().Contain("DNI [DOC_1]", "la palabra que dice qué es el marcador se queda");
        r.Texto.Should().Contain("Churros Mi Fritura SL").And.Contain("Frituritas Valencia")
            .And.Contain("18 de 09").And.Contain("30 del 09").And.Contain("juan perez");
        r.Identificadores.Should().ContainSingle().Which.Should().BeEquivalentTo(new IdentificadorEnmascarado(
            "[DOC_1]", "1233443F", "01233443F", TipoIdentificadorEnmascarado.DocumentoPersona));
    }

    [Theory]
    [InlineData("DNI 12345678Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("dni 12345678-z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("con el 12345678 Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("NIE X1234567L", "X1234567L", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("nie y-1234567-x", "Y1234567X", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("la empresa B12345674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("pasaporte PAA123456", "PAA123456", TipoIdentificadorEnmascarado.Pasaporte)]
    [InlineData("pasaporte nº 7K4410392", "7K4410392", TipoIdentificadorEnmascarado.Pasaporte)]
    [InlineData("TIE ABC123456", "ABC123456", TipoIdentificadorEnmascarado.Pasaporte)]
    [InlineData("escribe a marta.gil@ejemplo.es", "marta.gil@ejemplo.es", TipoIdentificadorEnmascarado.Correo)]
    [InlineData("DNI 12345678", "12345678", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("con DNI 12.345.678-Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("el 1.234.567 z", "01234567Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("DNI 12.345.678", "12345678", TipoIdentificadorEnmascarado.DocumentoPersona)]
    public void Cada_formato_se_enmascara(string texto, string normalizado, TipoIdentificadorEnmascarado tipo)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Identificadores.Should().ContainSingle();
        r.Identificadores[0].ValorNormalizado.Should().Be(normalizado);
        r.Identificadores[0].Tipo.Should().Be(tipo);
        r.Texto.Should().NotContain(r.Identificadores[0].ValorOriginal);
    }

    [Theory]
    [InlineData("la empresa ESB12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ES-B12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ES B12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ESB-12.345.674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa esb12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ESP1234567A entra", "la empresa [CIF_1] entra", "P1234567A")]
    [InlineData("NIF-IVA: ES12345678Z.", "NIF-IVA: [DOC_1].", "12345678Z")]
    [InlineData("NIF-IVA: ES-12345678-Z.", "NIF-IVA: [DOC_1].", "12345678Z")]
    [InlineData("NIF-IVA: ES 12.345.678-Z.", "NIF-IVA: [DOC_1].", "12345678Z")]
    [InlineData("NIF-IVA: es1234567z.", "NIF-IVA: [DOC_1].", "01234567Z")]
    [InlineData("NIF ES12345678", "NIF [DOC_1]", "12345678")]
    [InlineData("NIFES12345678Z", "NIF[DOC_1]", "12345678Z")]
    [InlineData("(ESX1234567L)", "([DOC_1])", "X1234567L")]
    [InlineData("(ES-X-1234567-L)", "([DOC_1])", "X1234567L")]
    [InlineData("(ES X1234567L)", "([DOC_1])", "X1234567L")]
    [InlineData("(esy1234567x)", "([DOC_1])", "Y1234567X")]
    [InlineData("la empresa ES.B12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ES\tB12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ES\u00A0B12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("la empresa ES\u2013B12345674 entra", "la empresa [CIF_1] entra", "B12345674")]
    [InlineData("NIF-IVA: ES.12345678Z.", "NIF-IVA: [DOC_1].", "12345678Z")]
    [InlineData("NIF-IVA: ES\u221212345678\u2212Z.", "NIF-IVA: [DOC_1].", "12345678Z")]
    [InlineData("(ES\u00A0X\u20101234567\u2010L)", "([DOC_1])", "X1234567L")]
    public void Reconoce_el_formato_de_IVA_intracomunitario_espanol(string texto, string esperado, string normalizado)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Identificadores.Should().ContainSingle().Which.ValorNormalizado.Should().Be(normalizado);
        r.Restaurar(r.Texto).Should().Be(texto, "el prefijo se devuelve junto con el identificador");
    }

    [Theory]
    [InlineData("ESB12345674, es decir, B-12345674", "[CIF_1], es decir, [CIF_1]")]
    [InlineData("B12345674 (IVA ES B12345674)", "[CIF_1] (IVA [CIF_1])")]
    [InlineData("12345678Z y ES12345678Z y ES-12345679S", "[DOC_1] y [DOC_1] y [DOC_2]")]
    [InlineData("ES1234567L y 01234567L", "[DOC_1] y [DOC_1]")]
    [InlineData("ESX1234567L y x-1234567-l", "[DOC_1] y [DOC_1]")]
    public void El_mismo_identificador_con_y_sin_prefijo_de_pais_recibe_el_mismo_marcador(string texto, string esperado) =>
        EnmascaradorIdentificadores.Enmascarar(texto).Texto.Should().Be(esperado);

    [Fact]
    public void Restaurar_pone_en_todas_las_apariciones_la_primera_grafia_del_identificador()
    {
        // Un marcador guarda una sola grafía, la primera, también cuando la diferencia es el
        // prefijo de país: cambia cómo se escribe el identificador, nunca cuál es.
        var conPrefijoDelante = EnmascaradorIdentificadores.Enmascarar("ESB12345674 y B-12345674");
        var sinPrefijoDelante = EnmascaradorIdentificadores.Enmascarar("B-12345674 y ESB12345674");

        conPrefijoDelante.Restaurar(conPrefijoDelante.Texto).Should().Be("ESB12345674 y ESB12345674");
        sinPrefijoDelante.Restaurar(sinPrefijoDelante.Texto).Should().Be("B-12345674 y B-12345674");
    }

    [Fact]
    public void EnmascararConTablaDe_casa_un_identificador_con_prefijo_de_pais_con_el_de_la_referencia()
    {
        var referencia = EnmascaradorIdentificadores.Enmascarar("alta de la empresa B12345674");

        EnmascaradorIdentificadores.EnmascararConTablaDe(referencia, ["Nave ESB12345674", "Nave ES-A12345674"])
            .Should().Equal("Nave [CIF_1]", "Nave [CIF_2]");
    }

    [Theory]
    [InlineData("mi DNI es 12345678Z", "mi DNI es [DOC_1]")]
    [InlineData("el CIF es B12345674", "el CIF es [CIF_1]")]
    [InlineData("somos clientes B12345674", "somos clientes [CIF_1]")]
    [InlineData("los trabajadores 12345678Z", "los trabajadores [DOC_1]")]
    [InlineData("los lunes 612345678", "los lunes [TEL_1]")]
    [InlineData("el fijo es 912 345 678", "el fijo es [TEL_1]")]
    [InlineData("VATES-B12345674", "VATES-[CIF_1]")]
    [InlineData("EL DNI ES 12345678Z", "EL DNI ES [DOC_1]")]
    [InlineData("EL CIF ES B12345674", "EL CIF ES [CIF_1]")]
    public void Una_palabra_acabada_en_es_se_queda_en_el_texto(string texto, string esperado)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Restaurar(r.Texto).Should().Be(texto);
    }

    [Theory]
    [InlineData("B-12.345.674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("b12.345.674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("B 12.345.674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("B 12 345 674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("B-1.234.567-4", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("P-1.234.567-D", "P1234567D", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("P1234567.A", "P1234567A", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("B.12345674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("B\u201312345674", "B12345674", TipoIdentificadorEnmascarado.NifEmpresa)]
    [InlineData("X-1.234.567-L", "X1234567L", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("x.1234567.l", "X1234567L", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("X 1 234 567 L", "X1234567L", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12345678.Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12.345.678.z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12 345 678 Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12-345-678-z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12\u2212345\u2212678\u2212Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    [InlineData("12\u00A0345\u00A0678\u00A0Z", "12345678Z", TipoIdentificadorEnmascarado.DocumentoPersona)]
    public void Cada_grafia_con_separadores_se_enmascara_entera(string escrito, string normalizado, TipoIdentificadorEnmascarado tipo)
    {
        var r = EnmascaradorIdentificadores.Enmascarar($"alta de {escrito}, gracias");

        r.Identificadores.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { ValorOriginal = escrito, ValorNormalizado = normalizado, Tipo = tipo });
        r.Texto.Should().MatchRegex(@"^alta de \[(?:DOC|CIF)_1\], gracias$");
    }

    [Theory]
    [InlineData("DNI12345678Z", "DNI[DOC_1]")]
    [InlineData("DNI.12345678Z", "DNI.[DOC_1]")]
    [InlineData("dni12345678", "dni[DOC_1]")]
    [InlineData("DNI 12 345 678", "DNI [DOC_1]")]
    [InlineData("NIEX1234567L", "NIE[DOC_1]")]
    [InlineData("CIFB12345674", "CIF[CIF_1]")]
    [InlineData("NIFB12345674", "NIF[CIF_1]")]
    [InlineData("DNI 12345678 - Z", "DNI [DOC_1]")]
    [InlineData("NIE: X1234567 \u2013 L", "NIE: [DOC_1]")]
    public void El_rotulo_pegado_o_con_punto_se_queda_y_el_identificador_no(string texto, string esperado) =>
        EnmascaradorIdentificadores.Enmascarar(texto).Texto.Should().Be(esperado);

    [Theory]
    [InlineData("INFO@EMPRESA.ES B12345674", "[CORREO_1] [CIF_1]")]
    [InlineData("info@empresa.es-B12345674", "[CORREO_1]-[CIF_1]")]
    [InlineData("INFO@EMPRESA.ES 12345678Z", "[CORREO_1] [DOC_1]")]
    [InlineData("INFO@EMPRESA.ES B-12.345.674", "[CORREO_1] [CIF_1]")]
    [InlineData("EL CORREO ES 12345678Z@EJEMPLO.ES", "EL CORREO ES [CORREO_1]")]
    [InlineData("ES B12345674@gestoria.example", "ES [CORREO_1]")]
    [InlineData("DNI 12345678 - B-12345674", "DNI [DOC_1] - [CIF_1]")]
    [InlineData("DNI 12345678 - X-1234567-L", "DNI [DOC_1] - [DOC_2]")]
    [InlineData("DNI 12345678 - J.PEREZ@EMPRESA.ES", "DNI [DOC_1] - [CORREO_1]")]
    [InlineData("Pedido 12345678 - B-12345674", "Pedido 12345678 - [CIF_1]")]
    [InlineData("DNI 12345678.B-12345674", "DNI [DOC_1].[CIF_1]")]
    [InlineData("12 345 678 B-12345674", "[DOC_1] [CIF_1]")]
    [InlineData("12345678 B-12345674", "[DOC_1] [CIF_1]")]
    [InlineData("12345678 X-1234567-L", "[DOC_1] [DOC_2]")]
    [InlineData("documento 12 612 345 678", "documento 12 [TEL_1]")]
    [InlineData("3.12.345.678Z", "3.[DOC_1]")]
    [InlineData("1.12345678Z", "1.[DOC_1]")]
    [InlineData("12345678 b 12345674", "[DOC_1] [CIF_1]")]
    [InlineData("del 20261010 a 20261020", "del [DOC_1] 20261020")]
    [InlineData("612 345 003 4 12345678 Z", "[TEL_1] [TEL_2] [DOC_1]")]
    [InlineData("DNI 12.003.456 1 12345678 Z", "DNI [DOC_1] [TEL_1] [DOC_2]")]
    [InlineData("612 345 003 (2) 12345678-Z", "[TEL_1] ([TEL_2]) [DOC_1]")]
    [InlineData("+34 912 345 678 0034 612 345 678 12.345.678-Z", "[TEL_1] [TEL_2] [DOC_1]")]
    public void Dos_identificadores_seguidos_salen_cada_uno_con_su_marcador(string texto, string esperado)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Restaurar(r.Texto).Should().Be(texto);
    }

    [Theory]
    [InlineData("DNI 12345678 - J. García", "DNI [DOC_1] - J. García")]
    [InlineData("DNI 12345678 - A partir de hoy", "DNI [DOC_1] - A partir de hoy")]
    [InlineData("DNI 12345678.A partir de hoy", "DNI [DOC_1].A partir de hoy")]
    public void Una_inicial_detras_del_documento_no_es_su_letra(string texto, string esperado)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Identificadores.Should().ContainSingle().Which.ValorNormalizado.Should().Be("12345678");
    }

    [Fact]
    public void Lo_que_sobresale_de_un_tramo_solapado_tambien_se_retira_y_se_restaura()
    {
        // El teléfono internacional no tiene longitud fija y toma las dos primeras cifras.
        const string texto = "llama al +34 612 345 678 12.345.678-Z hoy";

        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be("llama al [TEL_1].[DOC_1] hoy");
        r.Identificadores.Select(i => i.Tipo).Should().Equal(
            TipoIdentificadorEnmascarado.Telefono, TipoIdentificadorEnmascarado.Fragmento);
        r.Restaurar(r.Texto).Should().Be(texto);
    }

    [Fact]
    public void Entre_dos_identificadores_contiguos_no_queda_ninguna_cifra_ni_letra()
    {
        // Un tipo de la lista puede ir junto a cualquier otro sin impedir que se retire su
        // vecino: cada uno queda junto a otro igual que queda solo.
        (string Escrito, string Valor)[] identificadores =
        [
            ("marta.gil@ejemplo.es", "correo1"), ("INFO@EMPRESA.ES", "correo2"),
            ("612345678", "tel1"), ("912 345 678", "tel2"), ("+34 612 345 678", "tel3"), ("(91) 234 56 78", "tel4"),
            ("X1234567L", "nie"), ("X-1234567-L", "nie"), ("ESX1234567L", "nie"), ("X 1 234 567 L", "nie"),
            ("12345678Z", "dni"), ("12.345.678-Z", "dni"), ("12 345 678 Z", "dni"), ("ES 12345678Z", "dni"),
            ("DNI 12345678", "dniSinLetra"), ("DNI 12.345.678", "dniSinLetra"),
            ("B12345674", "cif"), ("B-12345674", "cif"), ("ES B12345674", "cif"), ("P1234567D", "cif2"),
            ("PAA123456", "pasaporte1"), ("pasaporte 7K4410392", "pasaporte2"),
        ];
        (string Escrito, string Valor)[] contiguos = [.. identificadores, ("ES91 2100 0418 4502 0005 1332", "cuenta")];
        string[] separadores = [" ", "  ", "\n", "\t", ", ", ";", ":", "/", "-", " - ", "\u2013", " \u2013 ", ".", ". ", " y "];

        // Un dominio sin su parte local o un prefijo de país suelto no identifican a nadie.
        static string SinMarcadores(string enmascarado) =>
            System.Text.RegularExpressions.Regex.Replace(enmascarado, @"\[[A-Z]+_\d+\]|@[A-Za-z.]+|\bES\b", "|");
        // Sin contar la conjunción que separa dos de ellos.
        static string Visible(string t) => string.Concat(SinMarcadores(t).Where(c => char.IsLetterOrDigit(c) && c != 'y'));

        var solos = contiguos.ToDictionary(
            i => i.Escrito, i => Visible(EnmascaradorIdentificadores.Enmascarar(i.Escrito).Texto));

        identificadores.Select(i => solos[i.Escrito]).Distinct()
            .Should().BeEquivalentTo(["", "DNI", "pasaporte"], "del identificador solo queda el rótulo que dice qué es");

        var fallos = new List<string>();
        foreach (var primero in contiguos)
        foreach (var segundo in contiguos)
        foreach (var separador in separadores)
        {
            var texto = primero.Escrito + separador + segundo.Escrito;
            var r = EnmascaradorIdentificadores.Enmascarar(texto);

            var esperado = solos[primero.Escrito] + solos[segundo.Escrito];
            var restaurado = primero.Valor == segundo.Valor || r.Restaurar(r.Texto) == texto;

            if (!esperado.Contains(Visible(r.Texto), StringComparison.Ordinal) || !restaurado)
                fallos.Add($"{texto} => {r.Texto}");
        }

        fallos.Should().BeEmpty();
    }

    [Fact]
    public void Conserva_la_seleccion_basica_entre_identificadores_contiguos()
    {
        const string ConPrefijo = "ES 12345679S";

        // Las letras de control de estos documentos son también iniciales de CIF o de NIE.
        string[] identificadores =
        [
            "11111111-H", "22222222 J", "33333333P", "44444444-A", "77777777 B", "12345651-X", "1234567-L", "2222222 P",
            "X1234567L", "Y-1234567-X", "B12345674", "P-1234567-D", "A 58818501", ConPrefijo, "DNI 12.003.456", "12.003.456-D",
            "612345678", "912 345 003", "+34 913 345 678", "marta.gil@ejemplo.es", "PAA123456",
        ];
        string[] separadores = [" ", "  ", "\n", "\t", ", ", ";", ":", "/", "-", " - ", "\u2013", " \u2013 ", ".", ". ", " y ", " 4 ", " (2) "];

        var parejas =
            from separador in separadores
            from a in identificadores
            from b in identificadores
            select a + separador + b;
        var trios =
            from separador in separadores
            from a in identificadores
            from b in identificadores
            from c in identificadores
            select a + separador + b + separador + c;

        // Un prefijo separado tras un punto pegado no cuenta como prefijo («EMPRESA.ES …»), y
        // las apariciones de un identificador se restauran con la grafía de la primera: esas
        // repeticiones no permiten reconstruir las posiciones.
        static bool RepiteElPrefijoTrasUnPunto(string t) =>
            t.StartsWith(ConPrefijo + ".", StringComparison.Ordinal) && t.LastIndexOf("." + ConPrefijo, StringComparison.Ordinal) > 0;

        var textos = parejas.Concat(trios).ToList();
        var fallos = textos.Where(t => !RepiteElPrefijoTrasUnPunto(t) && !ConservaLaSeleccionBasica(t)).Take(20).ToList();

        fallos.Should().BeEmpty();
        textos.Should().HaveCount(17 * (21 * 21 + 21 * 21 * 21));
        textos.Count(RepiteElPrefijoTrasUnPunto).Should().Be(1 + 21 + 20, "la excepción no abarca más que esas repeticiones");
    }

    /// <summary>
    /// Cada tramo de la selección básica sigue retirado entero, con su tipo y su valor
    /// normalizado, o dentro de uno del mismo documento escrito con más. Solo cede su letra
    /// final si con ella el control no cuadra y el del identificador que empieza en ella sí, y
    /// ese identificador se retira entero, con su inicial.
    /// </summary>
    private static bool ConservaLaSeleccionBasica(string texto)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);
        if (r.Restaurar(r.Texto) != texto)
            return false;

        var retirados = new List<(int Inicio, int Fin, IdentificadorEnmascarado Identificador)>();
        var (cursor, posicion) = (0, 0);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(r.Texto, @"\[[A-Z]+_\d+\]"))
        {
            var identificador = r.Buscar(m.Value)!;
            posicion += m.Index - cursor;
            retirados.Add((posicion, posicion + identificador.ValorOriginal.Length, identificador));
            posicion += identificador.ValorOriginal.Length;
            cursor = m.Index + m.Length;
        }

        var basicos = SeleccionBasica.Buscar(texto);
        return basicos.All(b => retirados.Any(x =>
            x.Inicio <= b.Inicio && b.Fin <= x.Fin && x.Identificador.Tipo == b.Tipo
            && (x.Identificador.ValorNormalizado == b.Valor
                || (x.Fin > b.Fin && x.Identificador.ValorNormalizado.StartsWith(b.Valor, StringComparison.Ordinal))))
            || CedeLaLetra(b)
            || basicos.Any(a => CedeLaLetra(a) && retirados.Any(y => y.Inicio == a.Fin - 1 && b.Inicio > y.Inicio && b.Fin <= y.Fin)));

        bool CedeLaLetra((int Inicio, int Fin, TipoIdentificadorEnmascarado Tipo, string Valor) b) =>
            b.Tipo == TipoIdentificadorEnmascarado.DocumentoPersona
            && ValidadorIdentificacion.LetraControlEsperada(b.Valor) != b.Valor[^1]
            && retirados.Any(x => x.Inicio <= b.Inicio && x.Identificador.Tipo == b.Tipo && x.Identificador.ValorNormalizado == b.Valor[..^1])
            && retirados.Any(y => y.Inicio == b.Fin - 1
                && (y.Identificador.Tipo == TipoIdentificadorEnmascarado.NifEmpresa
                    ? ValidadorIdentificacion.EsIdentificacionFiscalValida(y.Identificador.ValorNormalizado)
                    : ValidadorIdentificacion.LetraControlEsperada(y.Identificador.ValorNormalizado) == y.Identificador.ValorNormalizado[^1]));
    }

    [Theory]
    [InlineData("612345678")]
    [InlineData("912 345 678")]
    [InlineData("612 34 56 78")]
    [InlineData("91 234 56 78")]
    [InlineData("612-345-678")]
    [InlineData("+34 612 345 678")]
    [InlineData("0033 1 42 68 53 00")]
    [InlineData("+1 (202) 555-0123")]
    [InlineData("(91) 234 56 78")]
    [InlineData("(912) 345 678")]
    [InlineData("(91) 2345678")]
    [InlineData("(91)234-56-78")]
    [InlineData("(912)345678")]
    [InlineData("(912) 34 56 78")]
    [InlineData("(612) 345-678")]
    [InlineData("+34 (91) 234 56 78")]
    public void Telefonos_se_ocultan_y_restauran(string telefono)
    {
        var resultado = EnmascaradorIdentificadores.Enmascarar($"Llama al {telefono}");
        resultado.Texto.Should().Be("Llama al [TEL_1]");
        resultado.Restaurar(resultado.Texto).Should().Be($"Llama al {telefono}");
        resultado.Identificadores.Should().ContainSingle().Which.Tipo.Should().Be(TipoIdentificadorEnmascarado.Telefono);
    }

    [Theory]
    [InlineData("Tel. (91) 234 56 78 de la nave", "Tel. [TEL_1] de la nave")]
    [InlineData("tel(91) 234 56 78.", "tel[TEL_1].")]
    [InlineData("Centro Norte ((912) 345 678)", "Centro Norte ([TEL_1])")]
    [InlineData("Centro Norte (91) 234 56 78", "Centro Norte [TEL_1]")]
    public void El_telefono_con_prefijo_entre_parentesis_sale_entero_como_marcador(string texto, string esperado)
    {
        // El texto saliente no conserva ni el paréntesis ni una sola cifra del número.
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Texto.Should().NotMatchRegex(@"\d{2}");
    }

    [Theory]
    [InlineData("llamar a (91) y luego al 234 56 78")]
    [InlineData("hay (10) 123 45 67 unidades")]
    [InlineData("Almacén (nave 12) 345 678")]
    [InlineData("vence (9.10.2026) 10:00")]
    [InlineData("ver (91) 2345678901")]
    [InlineData("plazo (30) 123 456 días")]
    [InlineData("importe (91.234) 56 78")]
    [InlineData("el 12 (91) 23 45 67 89 0")]
    public void Un_parentesis_con_cifras_que_no_forman_un_telefono_no_se_toca(string texto)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Identificadores.Should().BeEmpty();
        r.Texto.Should().Be(texto);
    }

    [Fact]
    public void El_mismo_telefono_con_y_sin_parentesis_recibe_el_mismo_marcador()
    {
        var r = EnmascaradorIdentificadores.Enmascarar("(91) 234 56 78 y luego 913 345 678 y 91 234 56 78");

        // Los dos primeros son números distintos (912345678 contra 913345678); el
        // tercero repite el primero con otra grafía.
        r.Texto.Should().Be("[TEL_1] y luego [TEL_2] y [TEL_1]");
    }

    [Fact]
    public void EnmascararConTablaDe_reutiliza_marcadores_de_la_referencia_y_numera_los_nuevos()
    {
        var referencia = EnmascaradorIdentificadores.Enmascarar("Centro Norte (91) 234 56 78 con 12345678Z");

        var textos = EnmascaradorIdentificadores.EnmascararConTablaDe(
            referencia, ["Centro Norte 91 234 56 78", "Centro Sur (913) 345 678", "Nave 3", ""]);

        textos.Should().Equal("Centro Norte [TEL_1]", "Centro Sur [TEL_2]", "Nave 3", "");
        referencia.Identificadores.Should().HaveCount(2, "los nuevos pertenecen al candidato, no a la orden");
    }

    [Fact]
    public void Con_el_mismo_tramo_gana_el_documento_al_telefono()
    {
        var resultado = EnmascaradorIdentificadores.Enmascarar("pasaporte 612345678");

        resultado.Texto.Should().Be("pasaporte [DOC_1]");
        resultado.Identificadores.Should().ContainSingle().Which.Tipo.Should().Be(TipoIdentificadorEnmascarado.Pasaporte);
    }

    [Theory]
    [InlineData("mantenimiento del 18/09/2026 al 30/09/2026")]
    [InlineData("pedido 12345678 de material")]
    [InlineData("el pasaporte francés de Ana")]
    [InlineData("Centro Frituritas Valencia Norte, nave 7")]
    [InlineData("presupuesto de 12.345.678 euros")]
    [InlineData("pasaporte ABCDEFGHIJKLMNOPQRSTU1")]
    [InlineData("visita el 9.10.2026 10:00")]
    [InlineData("visita el 7-11-2026 09:30")]
    [InlineData("pedido 000123456")]
    [InlineData("presupuesto de 1.000.000.000 euros")]
    [InlineData("tenemos clientes 12345678 veces")]
    [InlineData("dentro de tres meses 1234567")]
    [InlineData("clientes12345678Z")]
    [InlineData("clientesB12345674")]
    [InlineData("pedido ES-2026-0012345")]
    [InlineData("referencia ES12345678")]
    [InlineData("referencia ES612345678")]
    [InlineData("referencia REF-2026-12-345-678-A")]
    [InlineData("Pedido 12345678 - a la atención de Marta")]
    [InlineData("la obra asciende a 12.345.678 euros")]
    [InlineData("presupuesto de 12 345 678 euros")]
    [InlineData("importe a 1234567.5 euros")]
    [InlineData("visita el 26.11.2027. A partir de esa fecha")]
    [InlineData("del 2027-10-25 a 2027-10-30")]
    [InlineData("Obra 1234567 - A Coruña")]
    [InlineData("Obra 1234551 - A Coruña")]
    [InlineData("referencia 12-345-678-A")]
    [InlineData("lote A-12-345-678")]
    [InlineData("Incidencia 1234567 - A revisar")]
    [InlineData("Pedido 12345678 - A la atención de Marta")]
    [InlineData("presupuesto de 12 345 678 y 3 céntimos")]
    [InlineData("12 345 678 a repartir")]
    [InlineData("aulas 12 101 102 y 103")]
    [InlineData("A 12.345.678 euros asciende la obra")]
    [InlineData("ASCIENDE A 12.345.678 EUROS")]
    [InlineData("apartado 3.12.345.678A")]
    [InlineData("expediente 2026/0012345 de la obra")]
    [InlineData("expediente 4502 0005 1332 a nombre de Ana")]
    [InlineData("expediente 4502-0005-1332")]
    [InlineData("expediente ES20260012345678")]
    [InlineData("referencia ES20-2026-0045-0012")]
    [InlineData("importe total de 1 234 567 890 euros")]
    public void Lo_que_no_es_un_identificador_no_se_toca(string texto)
    {
        // Enmascarar de más también es un fallo: un Centro o una fecha enmascarados
        // hacen que el modelo se abstenga en vez de resolverlos.
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Identificadores.Should().BeEmpty();
        r.Texto.Should().Be(texto);
    }

    [Fact]
    public void El_mismo_documento_escrito_dos_veces_recibe_el_mismo_marcador()
    {
        var r = EnmascaradorIdentificadores.Enmascarar(
            "alta de 12345678Z; repito, el 12345678-z. Y aparte X1234567L");

        r.Texto.Should().Be("alta de [DOC_1]; repito, el [DOC_1]. Y aparte [DOC_2]");
        r.Identificadores.Select(i => i.Marcador).Should().Equal("[DOC_1]", "[DOC_2]");
    }

    [Fact]
    public void Un_documento_con_la_letra_mal_se_enmascara_igual()
    {
        // Mal tecleado sigue siendo el DNI de alguien.
        var r = EnmascaradorIdentificadores.Enmascarar("DNI 12345678A");

        r.Texto.Should().Be("DNI [DOC_1]");
    }

    [Fact]
    public void Un_marcador_escrito_en_la_orden_se_desactiva_y_no_se_restaura()
    {
        // Sin esto, «[DOC_1]» escrito a mano recibiría al restaurar el DNI de otra persona.
        var r = EnmascaradorIdentificadores.Enmascarar("asigna [DOC_1] a la persona 12345678Z");

        r.Texto.Should().Be("asigna (DOC_1) a la persona [DOC_1]");
        r.Restaurar(r.Texto).Should().Be("asigna (DOC_1) a la persona 12345678Z");
    }

    [Fact]
    public void Restaurar_devuelve_el_original_y_deja_a_la_vista_los_marcadores_inventados()
    {
        var r = EnmascaradorIdentificadores.Enmascarar("de 12345678Z a marta.gil@ejemplo.es");

        r.Restaurar("persona [DOC_1], correo [CORREO_1], y [DOC_9]")
            .Should().Be("persona 12345678Z, correo marta.gil@ejemplo.es, y [DOC_9]");
        r.Buscar("[DOC_9]").Should().BeNull();
    }

    [Fact]
    public void Restaurar_no_confunde_un_marcador_con_otro_que_empieza_igual()
    {
        var r = EnmascaradorIdentificadores.Enmascarar("de 12345678Z");

        // Si Restaurar casara por prefijo, «[DOC_10]» recibiría el documento de [DOC_1].
        r.Restaurar("[DOC_10] y [doc_1]").Should().Be("[DOC_10] y [doc_1]");
    }

    [Theory]
    [InlineData("pasaporte ", "A")]
    [InlineData("", "a.")]
    [InlineData("DNI ", "1")]
    [InlineData("", "a@")]
    [InlineData("", "ES")]
    [InlineData("", "ES-")]
    [InlineData("", "B-12.")]
    [InlineData("", "12.345.")]
    [InlineData("NIF ", "1 234 ")]
    [InlineData("NIF", " ")]
    [InlineData("pasaporte", " ")]
    [InlineData("", "1234567 - O ")]
    [InlineData("", "J 12.345.678, ")]
    public void Una_entrada_hostil_muy_larga_no_dispara_el_tiempo(string prefijo, string ristra)
    {
        // El texto externo no es de confianza. Con un recorrido lineal esto gasta
        // milisegundos de CPU; con uno cuadrático, minutos. El techo solo separa esos dos.
        // Se mide la CPU de este hilo, no el reloj de pared: con la máquina cargada el
        // hilo pasa segundos esperando turno sin ejecutar nada del enmascarador, y un
        // cronómetro contaba esa espera como si fuera retroceso (21 s el 2026-09-24).
        // Vale mientras Enmascarar trabaje en el hilo que lo llama, como hoy: si un día
        // repartiera trabajo en otros hilos, esa CPU no contaría y este techo dejaría de
        // acotar el coste total.
        var texto = prefijo + string.Concat(Enumerable.Repeat(ristra, 100_000));

        var (r, cpu) = TiempoCpuDelHilo.Medir(() => EnmascaradorIdentificadores.Enmascarar(texto));

        cpu.Should().BeLessThan(TimeSpan.FromSeconds(5));
        r.Identificadores.Should().BeEmpty();
    }

    [Theory]
    [InlineData("12345678 B-")]
    [InlineData("612345678 ESB12345674 ")]
    [InlineData("612 345 678 ")]
    public void Una_ristra_muy_larga_de_identificadores_solapados_no_dispara_el_tiempo(string ristra)
    {
        var texto = string.Concat(Enumerable.Repeat(ristra, 20_000));

        var (r, cpu) = TiempoCpuDelHilo.Medir(() => EnmascaradorIdentificadores.Enmascarar(texto));

        cpu.Should().BeLessThan(TimeSpan.FromSeconds(5));
        r.Texto.Should().NotMatchRegex(@"(?<![_\d])\d", "las únicas cifras que quedan son las de los marcadores");
    }

    [Fact]
    public void El_correo_se_toma_entero_aunque_su_parte_local_parezca_un_DNI()
    {
        var r = EnmascaradorIdentificadores.Enmascarar("12345678z@ejemplo.es");

        r.Texto.Should().Be("[CORREO_1]");
        r.Identificadores.Should().ContainSingle().Which.Tipo.Should().Be(TipoIdentificadorEnmascarado.Correo);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("sin nada que retirar", "sin nada que retirar")]
    public void Un_texto_sin_identificadores_sale_igual(string? texto, string esperado)
    {
        var r = EnmascaradorIdentificadores.Enmascarar(texto);

        r.Texto.Should().Be(esperado);
        r.Identificadores.Should().BeEmpty();
    }
}
