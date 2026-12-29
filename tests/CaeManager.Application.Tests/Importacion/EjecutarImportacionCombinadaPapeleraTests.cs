using CaeManager.Application.Importacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// La importación Combinada (plantilla de Clientes, Empresas, Centros y Trabajadores) ante datos legítimos que antes
/// abortaban el archivo entero (C-06, C-07): un DNI de un Trabajador en la Papelera (el índice único lo incluye) y
/// dos Empresas cuyas razones sociales solo difieren en mayúsculas. La fila afectada se omite con su causal propia y
/// el resto se escribe (éxito parcial, DCR-12 B).
/// </summary>
public class EjecutarImportacionCombinadaPapeleraTests
{
    private const string EmpresaNueva = "Montajes del Ebro S.L.";
    private const string DniEnPapelera = "12345678Z";
    private const string DniSano = "00000000T";
    private const string DniOtro = "99999999R";
    private const string RazonSocialRepetida = "ACME Servicios S.L.";
    private const string EmpresaUnica = "Instalaciones Únicas S.L.";

    private static TrabajadorImportadoDto Trabajador(string razonSocial, string dni, int fila) =>
        new(razonSocial, "Lucía", "Fernández", dni, null, null, YaExiste: false, Hoja: "Trabajadores", Fila: fila);

    [Fact]
    public async Task Trabajador_nuevo_con_un_DNI_en_la_Papelera_se_omite_y_los_demas_se_crean()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.TrabajadorRepositorio.DnisEnPapelera.Add(DniEnPapelera);
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(EmpresaNueva, [], YaExiste: false, Fila: 2)],
            trabajadores: [Trabajador(EmpresaNueva, DniEnPapelera, 3), Trabajador(EmpresaNueva, DniSano, 4)]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Trabajadores");
        omitido.Fila.Should().Be(3);
        omitido.Motivo.Should().Contain("Papelera").And.Contain("restáuralo");
        resultado.TrabajadoresCreados.Should().Be(1, "la fila sana se escribe: éxito parcial, no 0 de N");
        escenario.TrabajadorRepositorio.Trabajadores.Should().ContainSingle().Which.Dni.Should().Be(DniSano);
    }

    /// <summary>
    /// La Empresa propia es la titular de los Centros propios (issue 748): ni fusionar ni reemplazar la convierten en Cliente
    /// empresarial, y el resto del archivo sigue.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Cliente_con_el_CIF_de_la_Empresa_propia_se_omite_sin_tocarla(bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var propia = new Empresa("Bodegas del Ebro S.L.", "B10380202");
        escenario.EmpresaRepositorio.Empresas.Add(propia);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes:
            [
                new ClienteImportadoDto("Bodegas Ebro Renombrada", "B10380202", true, YaExiste: true, Fila: 2),
                new ClienteImportadoDto("Cliente Uno S.A.", "B12345674", false, YaExiste: false, Fila: 3, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"),
            ]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        (omitido.Hoja, omitido.Fila).Should().Be(("Clientes", 2));
        omitido.Motivo.Should().Be("Este CIF es el de la empresa de tu organización, que no puede ser también un Cliente.");
        (propia.RazonSocial, propia.EsCritico, propia.EsPropia).Should().Be(("Bodegas del Ebro S.L.", (bool?)null, true));
        (resultado.ClientesCreados, resultado.ClientesActualizados).Should().Be((1, 0));
    }

    /// <summary>
    /// La fila rechazada declara la razón social de otro Cliente empresarial que ya existe: lo que la cite en las demás hojas
    /// no puede escribir en él, ni siquiera si otra fila lo identifica bien por su CIF.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task La_razon_social_de_la_fila_rechazada_no_lleva_a_otro_Cliente(bool reemplazar, bool otraFilaLoIdentifica)
    {
        const string razonSocial = "Acme S.L.";
        var escenario = new EscenarioImportacionCombinada();
        var proveedora = new Empresa("Bodegas del Ebro S.L.", "B10380202");
        var otro = Empresa.CrearComoCliente(razonSocial, "B12345674", false, notas: null, ejecutivoUsuarioId: null);
        var planta = new Centro(otro.Id, proveedora.Id, "Planta Norte");
        escenario.EmpresaRepositorio.Empresas.AddRange([proveedora, otro]);
        escenario.CentrosContexto.ListaCentros.Add(planta);
        List<ClienteImportadoDto> clientes = [new(razonSocial, "B10380202", false, YaExiste: true, Fila: 2)];
        if (otraFilaLoIdentifica)
            clientes.Add(new(razonSocial, "B12345674", false, YaExiste: true, Fila: 3));
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: clientes,
            // Si se resolviera, se crearía una Relación Empresarial: el doble de este escenario lanza.
            empresas: [new EmpresaCombinadaImportadaDto("Bodegas del Ebro S.L.", ["ACME S.L."], YaExiste: true, Fila: 4)],
            centros:
            [
                new CentroImportadoDto("Planta Norte", razonSocial, "Bodegas del Ebro S.L.", "C-9", "Calle Nueva, 1", null, null, YaExiste: true, Fila: 5),
                new CentroImportadoDto("Planta Sur", razonSocial, "Bodegas del Ebro S.L.", null, null, null, null, YaExiste: false, Fila: 6),
            ]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar);

        (resultado.CentrosCreados, resultado.CentrosActualizados, resultado.ClientesActualizados).Should().Be((0, 0, 0));
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        (planta.CodigoCentro, planta.Direccion).Should().Be((null, null));
        resultado.Omitidos.Select(o => o.Fila).Should().Equal(2, 4, 5, 6);
        resultado.Omitidos.Skip(1).Should().OnlyContain(o => o.Motivo.Contains("lleva el CIF de la empresa de tu organización"));
    }

    [Fact]
    public async Task Razones_sociales_que_solo_difieren_en_mayusculas_omiten_las_filas_que_las_citan_sin_elegir_una_al_azar()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(RazonSocialRepetida));
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(RazonSocialRepetida.ToUpperInvariant()));
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(EmpresaUnica));
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Cliente Uno S.A.", "B12345674", false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(RazonSocialRepetida, [], YaExiste: true, Fila: 3)],
            centros:
            [
                new CentroImportadoDto("Planta Norte", "Cliente Uno S.A.", RazonSocialRepetida, null, null, null, null, YaExiste: false, Fila: 4),
            ],
            trabajadores:
            [
                Trabajador(RazonSocialRepetida, DniSano, 5),
                Trabajador(EmpresaUnica, DniOtro, 6),
            ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().HaveCount(3).And.OnlyContain(o => o.Motivo.Contains("Hay varias empresas"));
        resultado.Omitidos.Select(o => o.Hoja).Should().BeEquivalentTo("Empresas", "Centros", "Trabajadores");
        resultado.ClientesCreados.Should().Be(1, "el resto del archivo sigue");
        resultado.TrabajadoresCreados.Should().Be(1);
        escenario.TrabajadorRepositorio.Trabajadores.Should().ContainSingle().Which.Dni.Should().Be(DniOtro);
    }

    [Fact]
    public async Task Clientes_empresariales_que_solo_difieren_en_mayusculas_no_se_resuelven_al_azar_en_Centros_ni_en_Empresas()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(
            Empresa.CrearComoCliente("Acme S.L.", "B12345674", false, notas: null, ejecutivoUsuarioId: null));
        escenario.EmpresaRepositorio.Empresas.Add(
            Empresa.CrearComoCliente("ACME S.L.", "P1234567D", false, notas: null, ejecutivoUsuarioId: null));
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(EmpresaUnica));
        var plan = EscenarioImportacionCombinada.Plan(
            // Si se resolviera al azar, la Relación Empresarial se crearía con uno de los dos: el doble de
            // relaciones de este escenario lanza si se le pide crear alguna.
            empresas: [new EmpresaCombinadaImportadaDto(EmpresaUnica, ["Acme S.L."], YaExiste: true, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Norte", "Acme S.L.", EmpresaUnica, null, null, null, null, YaExiste: false, Fila: 3)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().HaveCount(2).And.OnlyContain(o => o.Motivo.Contains("Hay varios Clientes empresariales"));
        resultado.Omitidos.Select(o => o.Hoja).Should().BeEquivalentTo("Empresas", "Centros");
        resultado.CentrosCreados.Should().Be(0);
    }
}
