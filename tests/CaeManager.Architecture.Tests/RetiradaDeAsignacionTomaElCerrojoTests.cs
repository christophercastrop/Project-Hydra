using System.Reflection;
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
/// asignación ya retirada. Por eso los llamadores se congelan por igualdad. La siembra Inbound retira una asignación creada
/// en su misma transacción, que nadie ve antes del COMMIT, y no necesita el cerrojo.
/// </para>
///
/// <para>
/// <b>Instrumento.</b> Recorre el IL de todos los métodos de los ensamblados de <c>src/</c> y busca, en cada posición,
/// <c>call</c> o <c>callvirt</c> con un token que se resuelva a <c>Retirar</c>: un falso negativo exigiría una llamada por
/// reflexión o por delegado construido en tiempo de ejecución. Los métodos de máquinas de estado y de cierres se atribuyen
/// al tipo que los declara.
/// </para>
/// </summary>
public class RetiradaDeAsignacionTomaElCerrojoTests
{
    private static readonly string[] EnsambladosDeSrc =
    [
        "CaeManager.Application", "CaeManager.Domain", "CaeManager.Infrastructure", "CaeManager.Migrations.PostgreSQL",
        "CaeManager.Web",
    ];

    private const BindingFlags Todos =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void Solo_retiran_asignaciones_el_handler_con_cerrojo_y_la_siembra()
    {
        var retirar = typeof(AsignacionTrabajadorContratoAcceso).GetMethod(nameof(AsignacionTrabajadorContratoAcceso.Retirar))!;

        var llamadores = EnsambladosDeSrc
            .SelectMany(n => Assembly.Load(n).GetTypes())
            .Where(t => t.GetMethods(Todos).Cast<MethodBase>().Concat(t.GetConstructors(Todos)).Any(m => Llama(m, retirar)))
            .Select(t => TipoDeclarante(t).FullName)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        llamadores.Should().Equal(
            [
                "CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso.RetirarTrabajadorContratoAccesoCommandHandler",
                "CaeManager.Infrastructure.Persistence.Seed.InboundDemoSeeder",
            ],
            "quien retira una asignación toma antes BloquearAsignacionParaRetirarAsync en su transacción, o la retirada no se "
            + "serializa con la emisión de la credencial de acceso");
    }

    private static bool Llama(MethodBase metodo, MethodInfo objetivo)
    {
        byte[]? il;
        try
        {
            il = metodo.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or BadImageFormatException)
        {
            return false;
        }
        if (il is null)
            return false;

        var argumentosTipo = metodo.DeclaringType is { IsGenericType: true } tipo ? tipo.GetGenericArguments() : null;
        var argumentosMetodo = metodo.IsGenericMethod ? metodo.GetGenericArguments() : null;
        for (var i = 0; i + 4 < il.Length; i++)
        {
            // call (0x28) y callvirt (0x6F), seguidos del token de 4 bytes. Se prueba cada posición: sin falsos negativos.
            if (il[i] != 0x28 && il[i] != 0x6F)
                continue;
            var token = BitConverter.ToInt32(il, i + 1);
            if ((token >> 24) is not (0x06 or 0x0A or 0x2B))
                continue;
            try
            {
                if (metodo.Module.ResolveMethod(token, argumentosTipo, argumentosMetodo) is MethodInfo llamado
                    && llamado.MetadataToken == objetivo.MetadataToken && llamado.Module == objetivo.Module)
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or BadImageFormatException)
            {
                // Bytes de un operando que no forman un token válido.
            }
        }
        return false;
    }

    private static Type TipoDeclarante(Type tipo)
    {
        while (tipo.DeclaringType is { } contenedor && tipo.Name.Contains('<'))
            tipo = contenedor;
        return tipo;
    }
}
