using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>Lo que la pantalla dice que volverá a Pendiente de subir al cambiar la Plataforma CAE de un acceso.</summary>
public class AcreditacionesDelCanalServiceTests
{
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly Guid _canal = Guid.NewGuid();

    private Documento Documento()
    {
        var documento = CaeManager.Domain.Documentos.Documento.DeTrabajador(
            Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private void Acreditacion(Documento documento, Guid canal, Action<AcreditacionDocumentoPlataforma>? estado = null)
    {
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal);
        estado?.Invoke(acreditacion);
        _documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
    }

    [Fact]
    public async Task Cuenta_las_anotadas_de_Documentos_operativos_del_acceso()
    {
        Acreditacion(Documento(), _canal, a => a.MarcarSubida());
        Acreditacion(Documento(), _canal, a => a.MarcarNoRequerida());
        Acreditacion(Documento(), _canal); // ya pendiente
        var sustituido = Documento();
        sustituido.SustituirPor(
            sustituido.NuevoDelMismoTitular(new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido),
            MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        Acreditacion(sustituido, _canal, a => a.MarcarSubida());
        var otroCanal = Guid.NewGuid();
        Acreditacion(Documento(), otroCanal, a => a.MarcarSubida());

        var totales = await new AcreditacionesDelCanalService(_documentos, new AcreditacionDocumentoPlataformaRepositorioFalso())
            .ContarQueVolverianAPendienteAsync([_canal], CancellationToken.None);

        totales.Should().BeEquivalentTo(new Dictionary<Guid, int> { [_canal] = 2 });
    }
}
