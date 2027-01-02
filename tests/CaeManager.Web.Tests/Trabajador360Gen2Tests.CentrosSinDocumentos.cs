using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public partial class Trabajador360Gen2Tests
{
    [Fact]
    public void Si_ningun_Centro_tiene_documentos_la_ficha_no_pide_bloqueos()
    {
        var id = Guid.NewGuid();
        var mediador = Registrar(new MediatorFalso());
        mediador.Detalles[id] = Detalle(id, "Javier", "Salas Moreno");
        mediador.Centros[id] = [Centro("Centro Este", "Naves Norte", EstadoDocumento.Vigente)];

        var cut = Renderizar(id);
        AbrirCentros(cut);

        cut.Find(".trabajador360-centros").TextContent.Should().Contain("Centro Este");
        mediador.Enviadas.OfType<ObtenerDocumentacionBloqueantePendienteQuery>().Should().BeEmpty();
    }
}
