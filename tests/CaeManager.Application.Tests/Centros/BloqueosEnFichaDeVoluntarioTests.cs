using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Centros;

public class BloqueosEnFichaDeVoluntarioTests
{
    [Fact]
    public async Task El_seguro_pendiente_de_la_Empresa_se_ve_en_el_Centro_pero_no_en_la_ficha_del_voluntario_inactivo()
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var voluntario = mundo.Trabajador();
        voluntario.CambiarTipoContratacion(TipoContratacion.Voluntario);
        mundo.Asignacion(voluntario, centro);
        var seguro = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro");
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(seguro.Id, centro.Id, incluido: true, bloqueaAcceso: true));
        var evaluacion = new EvaluacionDeAccesoPorCentroService(
            mundo.CentrosContexto, mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto,
            mundo.AsignacionesContexto, mundo.DocumentosContexto, new AlcanceDatosServiceFalso());
        var consulta = new ObtenerDocumentacionBloqueantePendienteQueryHandler(
            mundo.CentrosContexto, mundo.TiposDocumentoContexto, new EmpresasQueryContextFalso(),
            new VoluntariosInactivos(mundo.TrabajadoresContexto, new ProyectosQueryContextFalso()), evaluacion);

        var solicitud = new ObtenerDocumentacionBloqueantePendienteQuery { CentroIds = [centro.Id] };
        var bloqueo = (await consulta.Handle(solicitud, default)).Should().ContainSingle().Which;
        bloqueo.TipoDocumentoId.Should().Be(seguro.Id);
        bloqueo.TrabajadorId.Should().BeNull();

        (await consulta.Handle(solicitud with { TrabajadorId = voluntario.Id }, default)).Should().BeEmpty();
    }
}
