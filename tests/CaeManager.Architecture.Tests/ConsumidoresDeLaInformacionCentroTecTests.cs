using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>La Información del Centro entre Tenants (B-29) solo la piden los handlers del Tenant TEC que deciden antes la capacidad.</b>
///
/// <para>
/// <see cref="ILectorInformacionCentroTec"/> llama a las funciones <c>SECURITY DEFINER</c> que dan al Tenant TEC la
/// información, el PDF y el acuse de un Tenant TCE. Las funciones garantizan el Tenant TEC del contexto firmado y la lectura
/// efectiva de hoy en un contrato de acceso del Centro, pero no la capacidad ParticipanteTec ni el rol Administrador: los
/// comprueban los tres handlers de esta lista antes de llamar.
/// </para>
///
/// <para>
/// <see cref="IAlmacenInformacionCentroInbound"/> abre el PDF de la carpeta del Tenant TCE con su clave desde la petición del
/// Tenant TEC (opción (a) de Chris del 2026-12-09, «Puerta revisada (a)»): solo lo pide
/// <see cref="DescargarInformacionCentroTecQueryHandler"/>, con la referencia que devolvió la función definer. Otro consumidor
/// podría abrir binarios de otro Tenant sin el alcance de la base. Lee también los cuerpos de los métodos (IL), así que un
/// <c>GetRequiredService</c> o un cast tampoco pasan.
/// </para>
/// </summary>
public class ConsumidoresDeLaInformacionCentroTecTests
{
    private static readonly string[] EnsambladosEscaneados = ["CaeManager.Application", "CaeManager.Web", "CaeManager.Infrastructure"];

    private static readonly Type RegistroDi = typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions);

    private static readonly Type[] HandlersDelTenantTec =
    [
        typeof(ObtenerInformacionCentroTecQueryHandler),
        typeof(AcusarInformacionCentroCommandHandler),
        typeof(DescargarInformacionCentroTecQueryHandler),
    ];

    [Fact]
    public void Solo_los_handlers_del_Tenant_TEC_piden_el_lector_de_la_Informacion_del_Centro()
    {
        NombranEnIl(typeof(ILectorInformacionCentroTec)).Should().BeEquivalentTo(
            [
                .. HandlersDelTenantTec,
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorInformacionCentroTecEnBase),
                RegistroDi,
            ],
            "otro consumidor leería o acusaría la información de un Tenant TCE sin la capacidad ParticipanteTec ni el rol Administrador");
    }

    [Fact]
    public void La_apertura_del_formulario_del_Centro_solo_se_resuelve_desde_su_descarga()
    {
        NombranEnIl(typeof(ILectorArchivoFormularioCentroTec)).Should().BeEquivalentTo(
            [
                typeof(DescargarFormularioCentroTecQueryHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorArchivoFormularioCentroTecEnBase),
                RegistroDi,
            ]);
    }

    [Fact]
    public void Solo_la_descarga_del_Tenant_TEC_abre_el_PDF_del_Tenant_TCE()
    {
        NombranEnIl(typeof(IAlmacenInformacionCentroInbound)).Should().BeEquivalentTo(
            [
                typeof(DescargarInformacionCentroTecQueryHandler),
                // La implementación (el mismo adaptador que abre los originales) y su registro.
                typeof(CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound),
                RegistroDi,
            ],
            "abrir el PDF de otro Tenant solo es legítimo con la referencia de la función definer y después de la capacidad");
    }

    [Fact]
    public void Los_handlers_del_Tenant_TEC_piden_la_capacidad_y_el_rol_antes_de_llamar()
    {
        // Control: si un handler dejara de inyectar la puerta o el usuario, no podría comprobarlos.
        foreach (var handler in HandlersDelTenantTec)
        {
            var parametros = handler.GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToList();
            parametros.Should().Contain(typeof(CaeManager.Application.Inbound.Autorizacion.IAutorizacionInbound), handler.Name);
            parametros.Should().Contain(typeof(CaeManager.Application.Common.ICurrentUserService),
                $"{handler.Name}: {nameof(AutorizacionLecturaAutoridad.EsAdministradorAsync)} lee el rol efectivo");
            parametros.Should().Contain(typeof(ILectorInformacionCentroTec), handler.Name);
        }
    }

    private static List<Type> NombranEnIl(Type puerto) => EnsambladosEscaneados
        .Select(ReflexionArquitecturaHelper.CargarAssembly)
        .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, puerto))
        .Select(Exterior)
        .Distinct()
        .ToList();

    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }
}
