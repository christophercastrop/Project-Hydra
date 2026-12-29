using CaeManager.Application.Empresas;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>La vista previa de la plantilla CAE completa no promete lo que el límite de Empresa propia (D-P11) va a omitir.</summary>
public class LimiteEmpresaPropiaEnElPlanTests
{
    private static PlanImportacionDto PlanConDosEmpresasNuevas() => EscenarioImportacion.Plan(
        empresas: [new EmpresaImportadaDto("Primera S.L.", YaExiste: false), new EmpresaImportadaDto("Segunda S.L.", YaExiste: false, "Empleados", 3)],
        trabajadores:
        [
            new TrabajadorImportadoDto("Primera S.L.", "Ana", "Gil", "11111111H", null, null, YaExiste: false),
            new TrabajadorImportadoDto("Segunda S.L.", "Marta", "Ruiz", "12345678Z", null, null, YaExiste: false),
        ],
        documentos: [new DocumentoImportadoDto("12345678Z", EscenarioImportacion.TipoDocumentoConocido, new DateOnly(2026, 1, 1), YaExiste: false)],
        asignaciones: [new AsignacionImportadaDto("12345678Z", EscenarioImportacion.CentroConocido, YaExiste: false, Fila: 7)]);

    [Fact]
    public async Task La_consulta_de_analisis_omite_la_segunda_Empresa_y_lo_que_colgaba_de_ella()
    {
        var escenario = new EscenarioImportacion();
        var handler = new AnalizarImportacionExcelQueryHandler(
            new ParserFijo(PlanConDosEmpresasNuevas()),
            escenario.Recorte("Administrador", new Clientes.AlcanceDatosServiceFalso(tieneAccesoTotal: true)),
            Limite(escenario));

        var plan = await handler.Handle(new AnalizarImportacionExcelQuery([]), default);

        plan.Empresas.Should().ContainSingle().Which.RazonSocial.Should().Be("Primera S.L.");
        plan.Trabajadores.Should().ContainSingle().Which.Dni.Should().Be("11111111H");
        plan.Documentos.Should().BeEmpty();
        plan.Asignaciones.Should().BeEmpty();
        // Cada fila que cae se cuenta con su hoja: la Empresa, el Trabajador, su documento y su asignación.
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().HaveCount(4)
            .And.Contain(("Asignaciones", 7)).And.Contain(("Empleados", 3));
        plan.LimiteEmpresaRechazado.Should().BeTrue();
        plan.Omitidos[0].Motivo.Should().Be(ErroresLimiteEmpresaPropia.UnaSolaEmpresaPropia.Mensaje);
    }

    [Fact]
    public async Task Una_Empresa_que_ya_existe_no_gasta_el_limite()
    {
        var plan = EscenarioImportacion.Plan(
            empresas: [new EmpresaImportadaDto("Primera S.L.", YaExiste: true), new EmpresaImportadaDto("Segunda S.L.", YaExiste: false)]);

        var resultado = await Limite(new EscenarioImportacion()).AplicarAsync(plan, default);

        resultado.Should().BeSameAs(plan);
    }

    /// <summary>Una Empresa en la Papelera ocupa su razón social: ni se promete ni gasta el límite de la siguiente.</summary>
    [Fact]
    public async Task Una_razon_social_en_la_Papelera_no_gasta_el_limite()
    {
        var escenario = new EscenarioImportacion();
        var baja = new Empresa("Primera S.L.");
        baja.MarcarComoEliminado(Guid.NewGuid());
        escenario.EmpresaRepositorio.Agregar(baja);
        escenario.EmpresaRepositorio.TenantPropietarioId = baja.TenantId;

        var plan = await Limite(escenario).AplicarAsync(EscenarioImportacion.Plan(
            empresas: [new EmpresaImportadaDto("Primera S.L.", YaExiste: false), new EmpresaImportadaDto("Segunda S.L.", YaExiste: false)]), default);

        plan.Empresas.Should().ContainSingle().Which.RazonSocial.Should().Be("Segunda S.L.");
        plan.Omitidos.Should().ContainSingle().Which.Descripcion.Should().Be("Primera S.L.");
        plan.LimiteEmpresaRechazado.Should().BeFalse();
    }

    private static LimiteEmpresaPropiaEnElPlan Limite(EscenarioImportacion escenario) => escenario.LimiteEnElPlan(new LimiteDeUnaEmpresa());

    private sealed class ParserFijo(PlanImportacionDto plan) : IExcelImportacionParser
    {
        public Task<PlanImportacionDto> AnalizarAsync(Stream contenidoExcel, CancellationToken cancellationToken = default) =>
            Task.FromResult(plan);
    }

    private sealed class LimiteDeUnaEmpresa : ILimiteEmpresaPropia
    {
        public Task<Error?> ComprobarAltaAsync(int propiasAnadidasSinGuardar, bool esIntento, CancellationToken cancellationToken) =>
            Task.FromResult(propiasAnadidasSinGuardar >= 1 ? ErroresLimiteEmpresaPropia.UnaSolaEmpresaPropia : null);

        public Task<Error?> ComprobarGuardadoAsync(int propiasSinGuardar, CancellationToken cancellationToken) =>
            Task.FromResult<Error?>(null);

        public Task<Result> SerializarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken) =>
            operacion(cancellationToken);
    }
}
