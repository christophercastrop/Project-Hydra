using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Documentos;

public class ObtenerDocumentoPorIdPropietarioAusenteTests
{
    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Cliente)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    public async Task Sin_entidad_propietaria_con_acceso_total_no_revela_el_documento_ni_provoca_excepcion(
        AmbitoAplicacion ambito)
    {
        var tipo = new TipoDocumento("Certificado", 12, true, 1, ambito,
            RequisitoDocumental.Si, NaturalezaJuridica.PracticaSector);
        var propietarioId = Guid.NewGuid();
        var fecha = new DateOnly(2026, 3, 1);
        var documento = ambito switch
        {
            AmbitoAplicacion.Trabajador => Documento.DeTrabajador(propietarioId, tipo.Id, fecha, VigenciaDocumento.NoCaduca),
            AmbitoAplicacion.Empresa => Documento.DeEmpresa(propietarioId, tipo.Id, fecha, VigenciaDocumento.NoCaduca),
            AmbitoAplicacion.Cliente => Documento.DeCliente(propietarioId, tipo.Id, fecha, VigenciaDocumento.NoCaduca),
            AmbitoAplicacion.Vehiculo => Documento.DeVehiculo(propietarioId, tipo.Id, fecha, VigenciaDocumento.NoCaduca),
            _ => throw new ArgumentOutOfRangeException(nameof(ambito))
        };
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        // El Documento y su tipo existen; la entidad propietaria queda fuera de la consulta.
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            documentos, new EmpresasQueryContextFalso(), null!, tipos,
            new TrabajadoresQueryContextFalso(), new VehiculosVacios(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        var resultado = await handler.Handle(new ObtenerDocumentoPorIdQuery(documento.Id), default);

        resultado.Should().BeNull();
    }

    [Theory]
    [InlineData(true, "2026-06-30", "2026-06-30")] // llega antes que la calculada: es propia
    [InlineData(true, "2027-03-01", null)] // es la calculada
    [InlineData(false, "2026-06-30", null)] // sin vencimiento automático no hay calculada con la que comparar
    public async Task El_detalle_separa_el_vencimiento_propio_del_calculado(bool automatico, string vencimiento, string? propia)
    {
        var tipo = new TipoDocumento("Certificado", 12, automatico, 1, AmbitoAplicacion.Empresa,
            RequisitoDocumental.Si, NaturalezaJuridica.PracticaSector);
        var empresa = new CaeManager.Domain.Empresas.Empresa("Empresa de prueba", "B12345674");
        var vence = DateOnly.ParseExact(vencimiento, "yyyy-MM-dd");
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, new DateOnly(2026, 3, 1), VigenciaDocumento.VenceEl(vence));
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            documentos, empresas, null!, tipos, null!, null!, new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        var detalle = await handler.Handle(new ObtenerDocumentoPorIdQuery(documento.Id), default);

        detalle!.FechaVencimiento.Should().Be(vence);
        detalle.FechaVencimientoPropia.Should().Be(propia is null ? null : DateOnly.ParseExact(propia, "yyyy-MM-dd"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_detalle_dice_si_el_tipo_es_el_certificado_de_aptitud(bool marcado)
    {
        var tipo = new TipoDocumento(TipoDocumento.NombreCertificadoAptitud, 12, true, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        tipo.EstablecerSoloConclusionAptitud(marcado);
        // El propietario no influye en este dato: con una Empresa basta para que el detalle exista.
        var empresa = new CaeManager.Domain.Empresas.Empresa("Empresa de prueba", "B12345674");
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, new DateOnly(2026, 3, 1), VigenciaDocumento.NoCaduca);
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            documentos, empresas, null!, tipos, null!, null!, new AlcanceDatosServiceFalso(tieneAccesoTotal: true));

        var detalle = await handler.Handle(new ObtenerDocumentoPorIdQuery(documento.Id), default);

        detalle!.TipoDocumentoSoloConclusionAptitud.Should().Be(marcado);
    }

    private sealed class VehiculosVacios : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new TestAsyncQueryable<Vehiculo>(Array.Empty<Vehiculo>().AsQueryable());
    }
}
