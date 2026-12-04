using System.Reflection;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ControlAcceso;

/// <summary>
/// Invariantes de la asignación de un Centro a una persona con el rol «Control de acceso» (AF-01, H-7 del plan Inbound): sin
/// usuario o sin Centro no nace, guarda exactamente los dos que recibe, el Tenant no lo fija el dominio (lo sella el
/// interceptor al guardar) y no hay ninguna vía pública que la cambie después: asignar es insertar y retirar es borrar. La
/// base repite lo esencial con la FK compuesta y la RLS de UsuariosControlAccesoCentro
/// (UsuariosControlAccesoCentroBajoRuntimeTests); la regla de quién asigna, en ControlAccesoCentrosTests (Application).
/// </summary>
public class UsuarioControlAccesoCentroTests
{
    private static readonly Guid Usuario = Guid.Parse("0c0c0c0c-0000-0000-0000-000000000001");
    private static readonly Guid Centro = Guid.Parse("ce0ce0ce-0000-0000-0000-000000000001");

    [Fact]
    public void Nace_con_el_usuario_y_el_Centro_que_recibe()
    {
        var asignacion = new UsuarioControlAccesoCentro(Usuario, Centro);

        asignacion.UsuarioId.Should().Be(Usuario);
        asignacion.CentroId.Should().Be(Centro);
        asignacion.Id.Should().NotBeEmpty("cada asignación es una fila propia");
    }

    [Fact]
    public void El_Tenant_no_lo_fija_el_dominio()
    {
        // Lo sella TenantSelladoInterceptor al guardar: una asignación recién creada no lleva Tenant, y ningún Command lo puede
        // poner (el setter es privado).
        new UsuarioControlAccesoCentro(Usuario, Centro).TenantId.Should().BeEmpty();
    }

    [Fact]
    public void Sin_usuario_no_nace()
    {
        var crear = () => new UsuarioControlAccesoCentro(Guid.Empty, Centro);

        crear.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("usuarioId");
    }

    [Fact]
    public void Sin_Centro_no_nace()
    {
        var crear = () => new UsuarioControlAccesoCentro(Usuario, Guid.Empty);

        crear.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("centroId");
    }

    [Fact]
    public void Sin_usuario_ni_Centro_se_rechaza_primero_el_usuario()
    {
        var crear = () => new UsuarioControlAccesoCentro(Guid.Empty, Guid.Empty);

        crear.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("usuarioId");
    }

    [Fact]
    public void No_hay_ninguna_via_publica_que_cambie_una_asignacion_creada()
    {
        var tipo = typeof(UsuarioControlAccesoCentro);

        // Sin UPDATE: ni setters públicos ni métodos públicos propios que la muten. Reasignar es borrar e insertar.
        tipo.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true })
            .Select(p => p.Name)
            .Should().BeEmpty();
        tipo.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Should().BeEmpty();
    }

    [Fact]
    public void Solo_se_crea_con_usuario_y_Centro()
    {
        // El constructor sin parámetros es el de EF Core y no es público: no hay forma de crear una asignación vacía.
        typeof(UsuarioControlAccesoCentro).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Select(c => c.GetParameters().Select(p => p.Name))
            .Should().ContainSingle()
            .Which.Should().Equal("usuarioId", "centroId");
    }
}
