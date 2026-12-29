using CaeManager.Application.Importacion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Un campo que el dominio no admite al ACTUALIZAR omite solo su fila: el resto del archivo se importa, y la entidad que
/// ya estaba cargada queda como estaba, porque el guardado es uno para todo el archivo y se llevaría un cambio a medias.
/// </summary>
public class EjecutarImportacionCombinadaCampoNoValidoTests
{
    private const string Proveedora = "Instalaciones Únicas S.L.";

    [Fact]
    public async Task Una_razon_social_demasiado_larga_omite_su_fila_y_deja_intacto_al_Cliente_empresarial()
    {
        var escenario = new EscenarioImportacionCombinada();
        var existente = Empresa.CrearComoCliente("Cliente Actual S.A.", "B12345674", false, notas: null, ejecutivoUsuarioId: null);
        escenario.EmpresaRepositorio.Empresas.Add(existente);
        var larga = new string('A', Empresa.LongitudMaximaRazonSocial + 1);
        var plan = EscenarioImportacionCombinada.Plan(clientes:
        [
            new ClienteImportadoDto(larga, "B12345674", EsCritico: true, YaExiste: true, Fila: 2),
            new ClienteImportadoDto("Cliente Nuevo S.A.", "A58818501", EsCritico: false, YaExiste: false, Fila: 3, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"),
        ]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        (omitido.Hoja, omitido.Fila).Should().Be(("Clientes", 2));
        omitido.Motivo.Should().Contain("razón social").And.Contain("200");
        (resultado.ClientesActualizados, resultado.ClientesCreados).Should().Be((0, 1));
        (existente.RazonSocial, existente.EsCritico).Should().Be(("Cliente Actual S.A.", false));
    }

    /// <summary>La plantilla no trae el teléfono ni el puesto: completar otro campo no los toca.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Actualizar_un_Trabajador_conserva_los_campos_que_la_plantilla_no_trae(bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var empresa = new Empresa(Proveedora);
        escenario.EmpresaRepositorio.Empresas.Add(empresa);
        var existente = Trabajador.DeEmpresa(empresa.Id, "Lucía", "Fernández", "99999999R", null, null);
        existente.Actualizar("Lucía", "Fernández", null, null, "Observaciones", "Alias", "600000000", "Soldadora");
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(existente);
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto(Proveedora, "Lucía", "Fernández", "99999999R", null, "nuevo@ejemplo.es", YaExiste: true, Hoja: "Trabajadores", Fila: 2)]) with
        {
            TrabajadoresAlAnalizar = new Dictionary<int, Guid> { [2] = existente.Id },
        };

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: reemplazar);

        resultado.TrabajadoresActualizados.Should().Be(1);
        (existente.Email, existente.Telefono, existente.Puesto, existente.Observaciones, existente.Alias).Should()
            .Be(("nuevo@ejemplo.es", "600000000", "Soldadora", "Observaciones", "Alias"));
    }

    [Fact]
    public async Task Un_correo_demasiado_largo_omite_su_fila_y_deja_intacto_al_Trabajador()
    {
        var escenario = new EscenarioImportacionCombinada();
        var empresa = new Empresa(Proveedora);
        escenario.EmpresaRepositorio.Empresas.Add(empresa);
        var nacimiento = new DateOnly(1980, 1, 1);
        var existente = Trabajador.DeEmpresa(empresa.Id, "Lucía", "Fernández", "99999999R", nacimiento, "actual@ejemplo.es");
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(existente);
        var correoLargo = new string('a', Trabajador.LongitudMaximaEmail) + "@ejemplo.es";
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
        [
            new TrabajadorImportadoDto(Proveedora, "Lucía", "Fernández", "99999999R", new DateOnly(1990, 5, 5), correoLargo, YaExiste: true, Hoja: "Trabajadores", Fila: 2),
            new TrabajadorImportadoDto(Proveedora, "Marta", "Ruiz", "12345678Z", null, null, YaExiste: false, Hoja: "Trabajadores", Fila: 3),
        ]) with
        {
            TrabajadoresAlAnalizar = new Dictionary<int, Guid> { [2] = existente.Id },
        };

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        (omitido.Hoja, omitido.Fila).Should().Be(("Trabajadores", 2));
        omitido.Motivo.Should().Contain("email").And.Contain("200");
        (resultado.TrabajadoresActualizados, resultado.TrabajadoresCreados).Should().Be((0, 1));
        (existente.FechaNacimiento, existente.Email).Should().Be((nacimiento, "actual@ejemplo.es"),
            "la fila omitida no puede dejar guardada la mitad de sus datos");
    }
}