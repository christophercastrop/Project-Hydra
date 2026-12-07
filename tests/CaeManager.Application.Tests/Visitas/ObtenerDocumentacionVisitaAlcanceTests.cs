using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

public class ObtenerDocumentacionVisitaAlcanceTests
{
    [Fact]
    public async Task El_Gestor_CAE_ve_el_pendiente_del_Trabajador_fuera_de_cartera_solo_en_el_Centro_visible()
    {
        var hoy = DiaDeNegocio.Hoy();
        var empresaTitularDelCentro = Empresa.CrearComoCliente("Titular Demo SA", "B12345674", false, null, null);
        var empresaEmpleadora = new Empresa("Contratista Demo SL", "B87654323");
        var centroVisible = new Centro(empresaTitularDelCentro.Id, empresaEmpleadora.Id, "Nave Norte");
        var centroNoVisible = new Centro(empresaTitularDelCentro.Id, empresaEmpleadora.Id, "Nave Sur");
        var visitaVisible = new Visita(centroVisible.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null);
        var visitaNoVisible = new Visita(centroNoVisible.Id, hoy.AddDays(1), hoy.AddDays(1), notas: null);
        var trabajadorEnCartera = Trabajador.DeEmpresa(empresaEmpleadora.Id, "Luis", "Alonso", "12345678Z");
        var trabajadorFueraDeCartera = Trabajador.DeEmpresa(empresaEmpleadora.Id, "Ana", "García", "77189989B");
        var tipo = new TipoDocumento("Aptitud médica", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);

        var visitas = new VisitasEnMemoria([visitaVisible, visitaNoVisible],
            [new VisitaTrabajador(visitaVisible.Id, trabajadorEnCartera.Id),
             new VisitaTrabajador(visitaVisible.Id, trabajadorFueraDeCartera.Id),
             new VisitaTrabajador(visitaNoVisible.Id, trabajadorFueraDeCartera.Id)]);
        var centros = new CentrosQueryContextFalso { ListaCentros = { centroVisible, centroNoVisible } };
        var empresas = new EmpresasQueryContextFalso { ListaEmpresas = { empresaTitularDelCentro, empresaEmpleadora } };
        var trabajadores = new TrabajadoresQueryContextFalso { ListaTrabajadores = { trabajadorEnCartera, trabajadorFueraDeCartera } };
        var tipos = new TiposDocumentoQueryContextFalso { ListaTiposDocumento = { tipo } };
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(Documento.DeTrabajador(trabajadorEnCartera.Id, tipo.Id, hoy, VigenciaDocumento.NoCaduca));
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        var alcanceDatos = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsVisibles: [centroVisible.Id], trabajadorIdsVisibles: [trabajadorEnCartera.Id]);
        var handler = new ObtenerDocumentacionVisitaQueryHandler(
            visitas, centros, documentos, tipos, trabajadores, empresas, configuracion, alcanceDatos);

        var documentacion = await handler.Handle(new ObtenerDocumentacionVisitaQuery(visitaVisible.Id), CancellationToken.None);

        documentacion.Should().NotBeNull();
        var trabajadoresEnVisita = documentacion!.Trabajadores;
        trabajadoresEnVisita.Select(t => t.TrabajadorId)
            .Should().BeEquivalentTo([trabajadorEnCartera.Id, trabajadorFueraDeCartera.Id]);
        var dentroDeCartera = trabajadoresEnVisita.Single(t => t.TrabajadorId == trabajadorEnCartera.Id);
        dentroDeCartera.Documentacion.PeorEstado.Should().Be(EstadoDocumento.Vigente);
        var fueraDeCartera = trabajadoresEnVisita.Single(t => t.TrabajadorId == trabajadorFueraDeCartera.Id);
        fueraDeCartera.Documentacion.PeorEstado.Should().Be(EstadoDocumento.Faltante);
        fueraDeCartera.Documentacion.Documentos.Should().ContainSingle(d =>
            d.TrabajadorId == trabajadorFueraDeCartera.Id && d.TipoDocumentoId == tipo.Id && d.Estado == EstadoDocumento.Faltante);

        var documentacionNoVisible = await handler.Handle(new ObtenerDocumentacionVisitaQuery(visitaNoVisible.Id), CancellationToken.None);

        documentacionNoVisible.Should().BeNull();
    }

    private sealed class VisitasEnMemoria(IReadOnlyList<Visita> visitas, IReadOnlyList<VisitaTrabajador> asistentes) : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(visitas.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(asistentes.AsQueryable());
    }
}
