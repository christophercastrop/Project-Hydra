using System.Reflection;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Solo retira asignaciones de Trabajador quien toma el cerrojo de la pareja contrato y Trabajador.</b>
///
/// <para>
/// La emisión y la regeneración de la credencial de acceso del Tenant TCE comprueban la asignación con el cerrojo compartido
/// de la pareja (<c>CredencialAccesoRepository.ConVigenciaBloqueadaAsync</c>). La retirada lo toma en exclusivo con
/// <see cref="IDecisionesTenantTecRepository.BloquearAsignacionParaRetirarAsync"/>, pero solo porque
/// <c>RetirarTrabajadorContratoAccesoCommandHandler</c> lo llama: un escritor nuevo que llamara a
/// <see cref="AsignacionTrabajadorContratoAcceso.Retirar"/> sin el cerrojo volvería a dejar guardar una credencial con la
/// asignación ya retirada. Por eso los métodos que referencian <c>Retirar</c> se congelan por igualdad, contados por tipo
/// exterior: un segundo método llamador dentro de un tipo ya admitido también pone esto en rojo. La siembra Inbound retira
/// una asignación creada en su misma transacción, que nadie ve antes del COMMIT, y no necesita el cerrojo.
/// </para>
///
/// <para>
/// <b>Instrumento.</b> <see cref="GrafoDeLlamadasIl.QueReferencian"/> cuenta <c>call</c>, <c>callvirt</c>, <c>newobj</c>,
/// <c>ldftn</c>, <c>ldvirtftn</c> y <c>ldtoken</c>, así que también ve un delegado por grupo de métodos o un árbol de
/// expresión; las referencias que no resuelve quedan en <see cref="GrafoDeLlamadasIl.Irresolubles"/> y ponen esto en rojo.
/// <b>No ve</b> una llamada por reflexión, dos llamadas dentro del mismo método ni una escritura de <c>RetiradaEnUtc</c> que
/// no pase por <c>Retirar</c> (<c>ExecuteUpdateAsync</c> o SQL). El control negativo del instrumento (cuerpo, lambda y async)
/// vive en <see cref="UnicosLlamantesDeVincularTenantContratistaTests"/>.
/// </para>
/// </summary>
public class RetiradaDeAsignacionTomaElCerrojoTests
{
    private static readonly Assembly[] Produccion = new[] { "CaeManager.Application", "CaeManager.Domain", "CaeManager.Infrastructure",
        "CaeManager.Migrations.PostgreSQL", "CaeManager.Web" }.Select(Assembly.Load).ToArray();

    [Fact]
    public void Solo_retiran_asignaciones_el_handler_con_cerrojo_y_la_siembra()
    {
        var grafo = new GrafoDeLlamadasIl(Produccion);
        var retirar = typeof(AsignacionTrabajadorContratoAcceso).GetMethod(nameof(AsignacionTrabajadorContratoAcceso.Retirar))!;

        grafo.QueReferencian(retirar)
            .GroupBy(m => Exterior(m.DeclaringType!).FullName)
            .Select(g => $"{g.Key}: {g.Count()}")
            .Order(StringComparer.Ordinal)
            .Should().Equal(
                [
                    "CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso.RetirarTrabajadorContratoAccesoCommandHandler: 1",
                    "CaeManager.Infrastructure.Persistence.Seed.InboundDemoSeeder: 1",
                ],
                "quien retira una asignación toma antes BloquearAsignacionParaRetirarAsync en su transacción, o la retirada no "
                + "se serializa con la emisión de la credencial de acceso; si el llamador nuevo es legítimo, se revisa aquí");
        string.Join("\n", grafo.Irresolubles.Select(i => $"{i.Modulo.Assembly.GetName().Name}: {i.Detalle}"))
            .Should().BeEmpty("una arista perdida esconde un llamador");
    }

    // Los tipos que genera el compilador (máquinas de estado, clausuras) se cuentan como su tipo exterior.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }
}
