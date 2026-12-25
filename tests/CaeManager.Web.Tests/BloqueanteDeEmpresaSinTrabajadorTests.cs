using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Centros;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>La fila de un documento de Empresa sin Trabajador activo detrás no cuenta ni se rotula como una persona.</summary>
public class BloqueanteDeEmpresaSinTrabajadorTests
{
    [Fact]
    public void No_suma_un_Trabajador_bloqueado()
    {
        TextoBloqueoDeAcceso.TrabajadoresBloqueados([Fila(null)]).Should().Be(0);
        TextoBloqueoDeAcceso.TrabajadoresBloqueados([Fila(null), Fila(Guid.NewGuid())]).Should().Be(1);
    }

    [Fact]
    public void En_la_cola_es_una_fila_de_la_Empresa_sin_nombre_de_persona()
    {
        var item = ObtenerBandejaGestorQueryHandler.Fusionar(
            [], [], [Fila(null)], [], [], [], [], new DateOnly(2026, 1, 15), 48, 24).Should().ContainSingle().Subject;

        item.Titulo.Should().Be("Seguro (Empresa Contratista Demo SL)");
        item.TrabajadorId.Should().BeNull();
        item.TrabajadorNombre.Should().BeNull();
    }

    private static DocumentacionBloqueantePendienteDto Fila(Guid? trabajadorId) => new(
        Guid.NewGuid(), "Nave Norte", trabajadorId, trabajadorId is null ? null : "Ana Demo",
        Guid.NewGuid(), "Seguro", EmpresaId: Guid.NewGuid(), EmpresaNombre: "Contratista Demo SL",
        Ambito: AmbitoAplicacion.Empresa);
}
