using CaeManager.Domain.Centros;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Centros;

public class CentroTests
{
    [Fact]
    public void Crea_un_centro_valido()
    {
        var clienteId = Guid.NewGuid();
        var empresaId = Guid.NewGuid();

        var centro = new Centro(clienteId, empresaId, "Planta Zaragoza");

        centro.ClienteId.Should().Be(clienteId);
        centro.EmpresaId.Should().Be(empresaId);
        centro.Nombre.Should().Be("Planta Zaragoza");
    }

    [Theory]
    [InlineData(ViaAltaCentro.Outbound)]
    [InlineData(ViaAltaCentro.PropioInbound)]
    public void Editar_eliminar_y_restaurar_conserva_la_via_aun_con_la_misma_Empresa(ViaAltaCentro via)
    {
        var propia = Guid.NewGuid();
        var centro = new Centro(via, propia, propia, "Nave");
        centro.Actualizar("Nave norte", null, null, null, null);
        centro.MarcarComoEliminado(Guid.NewGuid());
        centro.Restaurar();

        centro.ViaAlta.Should().Be(via);
    }

    [Fact]
    public void El_alta_propia_requiere_la_misma_Empresa_y_la_via_debe_ser_conocida()
    {
        var propia = Guid.NewGuid();
        var ajena = () => new Centro(ViaAltaCentro.PropioInbound, Guid.NewGuid(), propia, "Nave");
        var sinVia = () => new Centro((ViaAltaCentro)0, propia, propia, "Nave");
        ajena.Should().Throw<ArgumentException>();
        sinVia.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Requiere_un_cliente_valido()
    {
        var accion = () => new Centro(Guid.Empty, Guid.NewGuid(), "Planta Zaragoza");

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Requiere_una_empresa_valida()
    {
        var accion = () => new Centro(Guid.NewGuid(), Guid.Empty, "Planta Zaragoza");

        accion.Should().Throw<ArgumentException>();
    }
}
