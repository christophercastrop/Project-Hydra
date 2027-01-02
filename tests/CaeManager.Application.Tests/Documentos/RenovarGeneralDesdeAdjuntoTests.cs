using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

public sealed class RenovarGeneralDesdeAdjuntoTests
{
    [Fact]
    public async Task Un_especifico_que_aparece_al_tomar_el_candado_impide_renovar_el_general_de_Trabajador()
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        var general = mundo.DocumentoDe(trabajador, mundo.Tipo(RequisitoDocumental.Si));
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(general);
        var especifico = Documento.DeTrabajador(trabajador.Id, general.TipoDocumentoId, general.FechaEmision,
            VigenciaDocumento.NoCaduca, destinatario: new DestinatarioDocumento(Guid.NewGuid()));
        var serializacion = new SerializacionAltasAcreditacionEmpresaFalsa
        {
            AlTomarElCandado = () => documentos.Documentos.Add(especifico)
        };
        var unidad = new UnitOfWorkFalso();
        var handler = new RenovarDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(),
            mundo.Acreditaciones, mundo.Servicio(), serializacion, new PublisherFalso(), unidad,
            new VerificadorArchivoAlmacenadoPermisivo(), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(),
            new RelevoDeteccionTrabajadoresFalso());
        var comando = new RenovarDocumentoCommand(general.Id, general.FechaEmision, null, "blob://renovado.pdf", null, NoCaduca: true)
        {
            AdjuntoSinDestinoConfirmado = true
        };

        var resultado = await handler.Handle(comando, default);

        resultado.Error.Codigo.Should().Be("Documento.DestinoAmbiguo");
        serializacion.Llamadas.Should().Be(1);
        documentos.Documentos.Should().Equal(general, especifico);
        general.EstaSustituido.Should().BeFalse();
        especifico.EstaSustituido.Should().BeFalse();
        unidad.VecesGuardado.Should().Be(0);
    }
}
