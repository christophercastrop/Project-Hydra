using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// Un voluntario inactivo no tiene bloqueos propios, pero el documento bloqueante que debe su Empresa sigue saliendo,
/// sin Trabajador (decisión del 2026-12-25).
/// </summary>
public class BloqueantesDeEmpresaConVoluntariosInactivosTests
{
    private readonly MundoAcreditaciones _mundo = new();
    private readonly Domain.Centros.Centro _centro;
    private readonly TipoDocumento _deEmpresa;
    private readonly TipoDocumento _deTrabajador;

    public BloqueantesDeEmpresaConVoluntariosInactivosTests()
    {
        _centro = _mundo.Centro();
        _deEmpresa = Exigido(AmbitoAplicacion.Empresa, "Seguro");
        _deTrabajador = Exigido(AmbitoAplicacion.Trabajador, "Formación");
    }

    [Fact]
    public async Task Con_solo_voluntarios_inactivos_queda_una_fila_de_la_Empresa_sin_Trabajador()
    {
        Voluntario("12345678Z");
        Voluntario("77189989B");

        var fila = (await ConsultarAsync()).Should().ContainSingle("la de Trabajador no sale y la de Empresa, una sola vez").Subject;

        fila.Ambito.Should().Be(AmbitoAplicacion.Empresa);
        fila.TipoDocumentoId.Should().Be(_deEmpresa.Id);
        fila.EmpresaId.Should().Be(_mundo.EmpresaId);
        fila.TrabajadorId.Should().BeNull();
        fila.TrabajadorNombre.Should().BeNull();
    }

    [Fact]
    public async Task Con_un_Trabajador_activo_las_filas_son_las_suyas_y_ninguna_sin_Trabajador()
    {
        Voluntario("12345678Z");
        var activo = _mundo.Trabajador("77189989B");
        _mundo.Asignacion(activo, _centro);

        var filas = await ConsultarAsync();

        filas.Should().HaveCount(2).And.OnlyContain(f => f.TrabajadorId == activo.Id);
    }

    [Fact]
    public async Task Con_el_documento_de_Empresa_en_regla_no_queda_nada()
    {
        Voluntario("12345678Z");
        _mundo.DocumentoDeEmpresa(_deEmpresa);

        (await ConsultarAsync()).Should().BeEmpty();
    }

    private TipoDocumento Exigido(AmbitoAplicacion ambito, string nombre)
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.Si, ambito, nombre);
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, _centro.Id, incluido: true, bloqueaAcceso: true));
        return tipo;
    }

    private void Voluntario(string dni)
    {
        var trabajador = _mundo.Trabajador(dni);
        trabajador.CambiarTipoContratacion(TipoContratacion.Voluntario);
        _mundo.Asignacion(trabajador, _centro);
    }

    private Task<IReadOnlyList<DocumentacionBloqueantePendienteDto>> ConsultarAsync()
    {
        var evaluacion = new EvaluacionDeAccesoPorCentroService(
            _mundo.CentrosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            _mundo.AsignacionesContexto, _mundo.DocumentosContexto, new AlcanceDatosServiceFalso());
        return new ObtenerDocumentacionBloqueantePendienteQueryHandler(
                _mundo.CentrosContexto, _mundo.TiposDocumentoContexto, new EmpresasQueryContextFalso(),
                new VoluntariosInactivos(_mundo.TrabajadoresContexto, new ProyectosQueryContextFalso()), evaluacion)
            .Handle(new ObtenerDocumentacionBloqueantePendienteQuery(), CancellationToken.None);
    }
}
