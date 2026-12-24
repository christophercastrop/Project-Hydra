using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

/// <summary>La alerta de empleador: lo leído en un Documento de Trabajador frente a la Empresa del Trabajador. Datos ficticios.</summary>
public class CotejoEmpleadorDocumentoTests
{
    private const string Cif = "B12345674";
    private const string OtroCif = "B10380186";
    private const string Dni = "12345678Z";

    [Theory]
    [InlineData("Montajes Norte S.L.", "Montajes Norte, S.L.")]
    [InlineData("MONTAJES NORTE SL", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte S. L.", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte S.L.U.", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte, Sociedad Limitada", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte, Sociedad de Responsabilidad Limitada Unipersonal", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte S.L. (Sociedad Unipersonal)", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte, S.L.", "Montajes Norte")]
    [InlineData("Grúas Ibáñez y Cía S.A.", "GRUAS IBAÑEZ & CIA, SOCIEDAD ANONIMA")]
    [InlineData("Olivar Sur S. Coop.", "Olivar Sur, Sociedad Cooperativa")]
    [InlineData("Olivar Sur S. Coop. And.", "Olivar Sur, Sociedad Cooperativa Andaluza")]
    [InlineData("Olivar Sur, S. Coop. Mad.", "Olivar Sur, S. Coop.")]
    [InlineData("Olivar Sur, S.Coop. Ltda. Extremeña", "Olivar Sur")]
    [InlineData("Peritos Sur, Sociedad Civil Profesional", "Peritos Sur, S.C.P.")]
    [InlineData("Montajes Norte S.A.L.", "Montajes Norte, Sociedad Anónima Laboral")]
    [InlineData("Minas de Sal", "Minas de Sal, S.L.")]
    [InlineData("MUELLER MONTAGE GMBH", "Müller Montage GmbH")]
    [InlineData("Muller Montage", "Müller Montage GmbH")]
    public void La_misma_razon_social_escrita_de_otra_forma_coincide(string leida, string razonSocial) =>
        Cotejar(leida, null, razonSocial, Cif).Should().Be(ResultadoCotejoEmpleador.Coincide);

    [Theory]
    [InlineData("Reformas Sur S.L.", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte S.A.", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte Servicios S.L.", "Montajes Norte, S.L.")]
    [InlineData("Montajes Norte S.L.", "Montajes Norte Servicios, S.L.")]
    [InlineData("Consultores SAP", "Consultores")]
    [InlineData("Grupo Sal", "Grupo, S.A.")]
    [InlineData("Olivar Sur S. Coop. And.", "Olivar Sur, S.L.")]
    [InlineData("S.L.", "Montajes Norte, S.L.")]
    public void Otra_razon_social_no_coincide_aunque_una_contenga_a_la_otra(string leida, string razonSocial) =>
        Cotejar(leida, null, razonSocial, Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", "")]
    [InlineData("—", null)]
    public void Sin_empleador_leido_no_se_afirma_nada(string? nombre, string? identificador)
    {
        Cotejar(nombre, identificador, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.SinCotejar);
        Cotejar(nombre, identificador, string.Empty, null).Should().Be(ResultadoCotejoEmpleador.SinCotejar);
    }

    [Theory]
    [InlineData(Cif, ResultadoCotejoEmpleador.Coincide)]
    [InlineData("b-12.345.674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("ESB12345674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData(OtroCif, ResultadoCotejoEmpleador.NoCoincide)]
    public void Solo_con_el_identificador_fiscal_se_coteja(string identificador, ResultadoCotejoEmpleador esperado) =>
        Cotejar(null, identificador, "Montajes Norte, S.L.", Cif).Should().Be(esperado);

    /// <summary>Con el rótulo delante el identificador decide igual, aunque el nombre leído sea el comercial.</summary>
    [Theory]
    [InlineData("CIF: ")]
    [InlineData("NIF ")]
    [InlineData("N.I.F. ")]
    [InlineData("C.I.F. nº ")]
    [InlineData("NIF/CIF: ")]
    [InlineData("NIF-IVA: ES")]
    [InlineData("NIF")]
    [InlineData("Código de identificación fiscal: ")]
    [InlineData("CIF empresa: ")]
    [InlineData("Identificación fiscal: ")]
    [InlineData("VAT No. ES")]
    [InlineData("VAT ")]
    [InlineData("NIFES")]
    [InlineData("N.I.F.")]
    [InlineData("NºCIF ")]
    [InlineData("Nº")]
    [InlineData("CIF – ")]
    [InlineData("Montajes Norte, S.L. ")]
    public void Un_identificador_con_rotulo_se_coteja_igual(string rotulo)
    {
        Cotejar(null, rotulo + OtroCif, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);
        Cotejar("Montajes Norte, S.L.", rotulo + OtroCif, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);
        Cotejar("Marca Comercial", rotulo + Cif, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.Coincide);
    }

    [Theory]
    [InlineData("NIF: B10380186 (empresa)", ResultadoCotejoEmpleador.NoCoincide)]
    [InlineData("CIF B–10.380—186", ResultadoCotejoEmpleador.NoCoincide)]
    [InlineData("ES\nB12345674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("B-12345\n674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("CIF: B-12345\n674 (empresa)", ResultadoCotejoEmpleador.Coincide)]
    public void El_texto_de_alrededor_y_los_separadores_no_impiden_decidir(string identificador, ResultadoCotejoEmpleador esperado)
    {
        Cotejar("Marca Comercial", identificador, "Montajes Norte, S.L.", Cif).Should().Be(esperado);
        Cotejar("Montajes Norte, S.L.", identificador, "Montajes Norte, S.L.", Cif).Should().Be(esperado);
    }

    /// <summary>El control de un NIF de Empresa en letra o en cifra es el mismo NIF.</summary>
    [Theory]
    [InlineData("G1234567D", "G12345674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("G12345674", "G1234567D", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("CIF G12345674 / NIF G1234567D", "G12345674", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("F1234567D", "G12345674", ResultadoCotejoEmpleador.NoCoincide)]
    public void El_control_en_letra_o_en_cifra_es_el_mismo_nif(string leido, string ficha, ResultadoCotejoEmpleador esperado) =>
        Cotejar("Marca Comercial", leido, "Asociación Norte", ficha).Should().Be(esperado);

    [Fact]
    public void El_mismo_identificador_repetido_es_uno_solo() =>
        Cotejar(null, $"CIF {OtroCif} / NIF ES{OtroCif}", "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);

    /// <summary>El identificador manda sobre la razón social, en los dos sentidos.</summary>
    [Fact]
    public void El_identificador_fiscal_manda_sobre_la_razon_social()
    {
        Cotejar("Marca Comercial", Cif, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.Coincide);
        Cotejar("Montajes Norte, S.L.", OtroCif, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);
    }

    /// <summary>El identificador decide cuando es el NIF de una Empresa; en lo demás decide la razón social.</summary>
    [Theory]
    [InlineData("65 170839 J 003")]
    [InlineData("87654321X")]
    [InlineData("X1234567L")]
    [InlineData("B12345670")]
    [InlineData("DE123456789")]
    [InlineData("DNI: 87654321X")]
    [InlineData("N.I.F. 87654321-X")]
    [InlineData("NIF87654321X")]
    [InlineData("NIE X1234567L")]
    [InlineData("CIF: B10380186 / CIF: B12345674")]
    [InlineData("CIF B10380186, DNI 87654321X")]
    [InlineData("B10380186 o B12345674")]
    [InlineData("CIF B10380186, DNI87654321X")]
    [InlineData("CIF XB10380186")]
    [InlineData("Cuenta 28B10380186")]
    [InlineData("CIF B103801860001")]
    [InlineData("CIF B10380186X")]
    [InlineData("ES91 2100 0418 4502 0005 1332")]
    [InlineData("Afiliación 281234567840")]
    [InlineData("N.I.F. 12345674-A")]
    [InlineData("C.C.C. 12345674 01")]
    [InlineData("N. 12345674-X")]
    [InlineData("IVA AT U12345674")]
    public void El_cotejo_por_identificador_solo_usa_el_nif_de_una_empresa(string identificador)
    {
        Cotejar(null, identificador, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.SinCotejar);
        Cotejar("Montajes Norte SL", identificador, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.Coincide);
        Cotejar("Reformas Sur SL", identificador, "Montajes Norte, S.L.", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);
    }

    [Theory]
    [InlineData(null, Dni, ResultadoCotejoEmpleador.Coincide)]
    [InlineData("Juan Prueba Demo", null, ResultadoCotejoEmpleador.Coincide)]
    [InlineData("PRUEBA DEMO, JUAN", null, ResultadoCotejoEmpleador.Coincide)]
    [InlineData("Prueba Demo, Juan", "87654321X", ResultadoCotejoEmpleador.Coincide)]
    [InlineData("Luis Muestra Demo", null, ResultadoCotejoEmpleador.NoCoincide)]
    [InlineData("Montajes Norte S.L.", null, ResultadoCotejoEmpleador.NoCoincide)]
    [InlineData(null, Cif, ResultadoCotejoEmpleador.NoCoincide)]
    public void La_empresa_de_un_trabajador_autonomo_es_el_mismo(string? nombre, string? identificador, ResultadoCotejoEmpleador esperado) =>
        Cotejar(nombre, identificador, "Juan Prueba Demo", Dni).Should().Be(esperado);

    /// <summary>El giro «APELLIDOS, NOMBRE» es de personas: en una sociedad, otro orden es otra razón social.</summary>
    [Fact]
    public void En_una_sociedad_el_orden_de_las_palabras_cuenta() =>
        Cotejar("Norte Montajes", null, "Montajes Norte", Cif).Should().Be(ResultadoCotejoEmpleador.NoCoincide);

    [Fact]
    public void Si_la_empresa_no_tiene_identificador_decide_la_razon_social()
    {
        Cotejar("Montajes Norte SL", Cif, "Montajes Norte, S.L.", null).Should().Be(ResultadoCotejoEmpleador.Coincide);
        Cotejar("Reformas Sur SL", Cif, "Montajes Norte, S.L.", null).Should().Be(ResultadoCotejoEmpleador.NoCoincide);
        Cotejar(null, Cif, "Montajes Norte, S.L.", null).Should().Be(ResultadoCotejoEmpleador.SinCotejar);
    }

    [Theory]
    [InlineData("Montajes Norte S.L.", null)]
    [InlineData(null, Cif)]
    public void Sin_empresa_con_la_que_cotejar_un_empleador_leido_no_coincide(string? nombre, string? identificador) =>
        Cotejar(nombre, identificador, string.Empty, null).Should().Be(ResultadoCotejoEmpleador.NoCoincide);

    private static ResultadoCotejoEmpleador Cotejar(string? nombre, string? identificador, string razonSocial, string? identificadorEmpresa) =>
        CotejoEmpleadorDocumento.Cotejar(nombre, identificador, razonSocial, identificadorEmpresa);
}