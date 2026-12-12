using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Quién escribe el vínculo del contrato de acceso con el Tenant TEC desde la aplicación</b> (DN-1, decisión de Chris del
/// 2026-12-05). <see cref="ContratoAcceso.VincularTenantContratista"/> acepta cualquier Tenant que no sea el propio: no sabe
/// si el Gestor CAE puede ver ese Tenant TEC ni si es elegible. El vínculo por CIF no pasa por él (lo escribe la función
/// <c>app_inbound_vincular_contrato_por_cif</c>); los únicos que lo llaman en producción son el atajo «como en el contrato más
/// reciente», que copia el Tenant TEC de un contrato de su propia cartera tras comprobar su elegibilidad en la base, y las
/// dos siembras de demostración y de volumen. Un llamante nuevo podría vincular con un Tenant TEC que venga de la petición,
/// o vincular un contrato cerrado: el método tampoco exige <see cref="ContratoAcceso.EstaAbierto"/> (R3-02), que hoy
/// comprueba el handler del atajo y, por CIF, el Command y la función.
///
/// <para>
/// <b>Cómo se mide.</b> Con <see cref="GrafoDeLlamadasIl.QueReferencian"/> sobre el IL de Application, Domain, Infrastructure
/// y Web: los métodos cuyo cuerpo referencia el método, agrupados por su tipo exterior (una máquina de estados
/// <c>async</c> o una clausura cuentan como el tipo que las escribió). <b>No demuestra</b> qué Tenant TEC se pasa ni en qué
/// rama: eso lo prueban los tests de Application del atajo (<c>VincularTenantContratistaCommandTests</c>) y la integración
/// del predicado (<c>VinculoContratoPorCifBajoRuntimeTests</c>). Tampoco ve una llamada por reflexión.
/// </para>
/// </summary>
public class UnicosLlamantesDeVincularTenantContratistaTests
{
    private static readonly MethodInfo Vincular =
        typeof(ContratoAcceso).GetMethod(nameof(ContratoAcceso.VincularTenantContratista), [typeof(Guid)])!;

    private static Assembly[] Produccion =>
    [
        typeof(ICommand).Assembly,
        typeof(ContratoAcceso).Assembly,
        typeof(CaeManager.Infrastructure.Persistence.CaeManagerDbContext).Assembly,
        ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web"),
    ];

    [Fact]
    public void Solo_el_atajo_y_las_dos_siembras_llaman_a_VincularTenantContratista()
    {
        var grafo = new GrafoDeLlamadasIl(Produccion);

        Llamantes(grafo).Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.VincularComoEnContratoCommandHandler),
                typeof(CaeManager.Infrastructure.Persistence.Seed.InboundDemoSeeder),
                typeof(CaeManager.Infrastructure.Persistence.Seed.InboundVolumenSeeder),
            ],
            "un llamante nuevo de ContratoAcceso.VincularTenantContratista escribiría el Tenant TEC de un contrato sin la " +
            "función del vínculo por CIF ni el predicado de elegibilidad del atajo; si es legítimo, se revisa aquí");
        string.Join("\n", grafo.Irresolubles.Select(i => $"{i.Modulo.Assembly.GetName().Name}: {i.Detalle}"))
            .Should().BeEmpty("una arista perdida esconde un llamante");
    }

    [Fact]
    public void Control_negativo_un_llamante_nuevo_en_un_cuerpo_una_lambda_o_un_async_se_ve()
    {
        var grafo = new GrafoDeLlamadasIl([.. Produccion, typeof(UnicosLlamantesDeVincularTenantContratistaTests).Assembly]);

        Llamantes(grafo).Should().Contain(
            [typeof(LlamanteSinteticoEnCuerpo), typeof(LlamanteSinteticoEnLambda), typeof(LlamanteSinteticoAsincrono)],
            "si el grafo dejara de ver un cuerpo, una clausura o una máquina de estados, el test de arriba pasaría por ceguera");
        grafo.QueReferencian(Vincular).Select(m => m.DeclaringType!)
            .Should().Contain(t => t.DeclaringType == typeof(LlamanteSinteticoAsincrono),
                "la llamada del async vive en su máquina de estados anidada: el control prueba que se sube al tipo exterior");
    }

    private static List<Type> Llamantes(GrafoDeLlamadasIl grafo) =>
        grafo.QueReferencian(Vincular).Select(m => Exterior(m.DeclaringType!)).Distinct().ToList();

    // Los tipos que genera el compilador (máquinas de estado, clausuras) se cuentan como su tipo exterior.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }
}

// Llamantes sintéticos del control negativo, fuera de la clase de test para que su tipo exterior sea el suyo: nunca se ejecutan.
file static class LlamanteSinteticoEnCuerpo
{
    public static void Vincular(ContratoAcceso contrato, Guid tenant) => contrato.VincularTenantContratista(tenant);
}

file static class LlamanteSinteticoEnLambda
{
    public static Action Vincular(ContratoAcceso contrato, Guid tenant) => () => contrato.VincularTenantContratista(tenant);
}

file static class LlamanteSinteticoAsincrono
{
    public static async Task VincularAsync(ContratoAcceso contrato, Guid tenant)
    {
        await Task.Yield();
        contrato.VincularTenantContratista(tenant);
    }
}
