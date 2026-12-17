using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>IComandoDeControlAcceso</c> saca un comando de la lista de roles de escritura de <c>AutorizacionEscrituraBehavior</c>
/// para el rol ControlAcceso, la portería del Tenant TCE (decisión del 2026-11-23, opción B). Es una puerta de autorización, así
/// que el inventario se congela aquí: exactamente registrar una entrada y registrar una salida. Un comando nuevo que la
/// implemente tiene que verse en la revisión de ESTE test y cumplir las condiciones del marcador (acto de portería, acotado
/// por el Centro asignado en el handler, sin lectura de contratos, documentos ni validación).
///
/// <para>
/// Por reflexión sobre los ensamblados de <c>src</c>, no por el texto: ve el marcador aunque llegue heredado de un tipo base o
/// de otra interfaz, que un patrón sobre el código fuente no vería.
/// </para>
/// </summary>
public class ComandosDeControlAccesoInventariadosTests
{
    private static readonly string[] EnsambladosDeSrc =
    [
        "CaeManager.Application", "CaeManager.Domain", "CaeManager.Infrastructure", "CaeManager.Migrations.PostgreSQL",
        "CaeManager.Web",
    ];

    private static readonly Type[] ComandosEsperados =
        [typeof(RegistrarEntradaCommand), typeof(RegistrarSalidaCommand), typeof(RegistrarSalidaManualCommand)];

    private static List<Type> Marcados() =>
        EnsambladosDeSrc.SelectMany(n => Assembly.Load(n).GetTypes())
            .Where(t => t != typeof(IComandoDeControlAcceso) && typeof(IComandoDeControlAcceso).IsAssignableFrom(t))
            .ToList();

    [Fact]
    public void Exactamente_registrar_entrada_y_registrar_salida_implementan_IComandoDeControlAcceso()
    {
        Marcados().Should().BeEquivalentTo(ComandosEsperados,
            "IComandoDeControlAcceso deja escribir a la portería: un tipo nuevo que lo implemente, o uno de la lista que deje de " +
            "hacerlo, tiene que verse aquí y no perderse en el resto del repositorio");
    }

    [Fact]
    public void Ningun_comando_de_porteria_es_tambien_de_autoservicio_y_todos_son_comandos_Inbound()
    {
        foreach (var tipo in Marcados())
        {
            typeof(ICommandBase).IsAssignableFrom(tipo).Should().BeTrue($"{tipo.Name} tiene que ser un comando para que el behavior lo decida");
            typeof(IComandoInbound).IsAssignableFrom(tipo).Should().BeTrue(
                $"{tipo.Name}: un acto de portería es de Valida, y GuardaPorServicioBehavior lo exige en el papel Inbound");
            typeof(IComandoDeAutoservicio).IsAssignableFrom(tipo).Should().BeFalse(
                $"{tipo.Name}: el autoservicio abre el comando a Consulta y Cliente, y la portería no escribe datos propios");
        }
    }
}
