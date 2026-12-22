using CaeManager.Application.Common;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Quién lleva <see cref="IMemoDePresentacion"/>, la marca que exime a una memoria de descartarse en
/// <c>LecturaConVisibilidad</c>. Una memoria que intervenga en la autorización y la llevara dejaría que una revocación ya
/// confirmada no se viera, así que cada una nueva se añade aquí después de comprobar que nada autoriza con ella.
/// </summary>
public class MemosDePresentacionTests
{
    [Fact]
    public void Solo_el_contexto_del_marco_es_una_memoria_de_presentacion()
    {
        var marcadas = new[] { typeof(IMemoPorContexto).Assembly, typeof(Infrastructure.Persistence.CaeManagerDbContext).Assembly, typeof(ContextoMarcoDelAmbito).Assembly }
            .SelectMany(ReflexionArquitecturaHelper.TiposDe)
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IMemoDePresentacion).IsAssignableFrom(t));

        marcadas.Should().Equal([typeof(ContextoMarcoDelAmbito)], "lo que devuelve decide qué se ofrece en el marco y no autoriza nada");
    }
}
