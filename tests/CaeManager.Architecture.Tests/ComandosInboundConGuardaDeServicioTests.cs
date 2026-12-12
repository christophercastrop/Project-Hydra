using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Ningún comando Inbound sin guarda de servicio (B-02b; DN-21, punto 3). Todo comando de escritura
/// (<see cref="ICommandBase"/>) de <c>CaeManager.Application.Inbound</c> lleva <see cref="IComandoInbound"/>, salvo los
/// de <see cref="Exentos"/> con su motivo; ninguno de fuera lo lleva; y la guarda que lo comprueba
/// (<see cref="GuardaPorServicioBehavior{TRequest,TResponse}"/>) está registrada en el pipeline. Así un comando Inbound
/// nuevo no puede ejecutarse con papel Outbound por olvido. El mismo marcador lo somete a la puerta por producto de
/// Inbound (ADR-013 N-5, <c>PuertaLineaInboundBehavior</c>; su registro lo vigila <see cref="PuertaLineaInboundEnElPipelineTests"/>):
/// sin él, también se ejecutaría en un Tenant sin la línea Inbound vigente.
///
/// <para>
/// Mide por reflexión sobre el ensamblado compilado, no sobre el texto. Lo que no demuestra: que la guarda falle cerrada
/// (eso lo prueban <c>GuardaPorServicioBehaviorTests</c>) ni que el papel salga de la operación revalidada (los tests de
/// la vía de Operación Inbound y de <c>CurrentUserService</c>).
/// </para>
/// </summary>
public class ComandosInboundConGuardaDeServicioTests
{
    private const string EspacioInbound = "CaeManager.Application.Inbound.";

    /// <summary>Comandos de <c>CaeManager.Application.Inbound</c> que no llevan el marcador, con su motivo.</summary>
    private static readonly Dictionary<string, string> Exentos = new()
    {
        ["CaeManager.Application.Inbound.Comercial.Commands.ContratarLineaInbound.ContratarLineaInboundCommand"] =
            "Plano de Plataforma: lo ejecuta el Actor de Plataforma TALVEG bajo Sesión Privilegiada de Aprovisionamiento, " +
            "que no tiene papel de negocio (tenant isolation ≠ operational delegation ≠ platform privilege)",
        ["CaeManager.Application.Inbound.Comercial.Commands.CorregirLineaInbound.CorregirLineaInboundCommand"] =
            "Plano de Plataforma, como ContratarLineaInboundCommand",
        ["CaeManager.Application.Inbound.Comercial.Commands.DarDeBajaLineaInbound.DarDeBajaLineaInboundCommand"] =
            "Plano de Plataforma, como ContratarLineaInboundCommand",
        ["CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales.RotarClaveFirmaCredencialesCommand"] =
            "Plano de Plataforma; Actor de Plataforma TALVEG con AdminPlataforma global, fuera de Sesión Privilegiada; " +
            "sin papel de negocio",
        ["CaeManager.Application.Inbound.AutorizacionesLectura.Commands.AsignarTrabajadoresAutorizacion.AsignarTrabajadoresAutorizacionCommand"] =
            "Lado del Tenant TEC (DN-2): del marcador lo eximió que también lo hacía el Operador CAE externo que lo opera en Outbound, y la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec; desde B9-2 exige además rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, así que el Operador CAE externo ya no lo hace",
        ["CaeManager.Application.Inbound.AutorizacionesLectura.Commands.ConcederAutorizacionLectura.ConcederAutorizacionLecturaCommand"] =
            "Lado del Tenant TEC (DN-2): del marcador lo eximió que también lo hacía el Operador CAE externo que lo opera en Outbound, y la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec; desde B9-2 exige además rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, así que el Operador CAE externo ya no lo hace",
        ["CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RetirarTrabajadorAutorizacion.RetirarTrabajadorAutorizacionCommand"] =
            "Lado del Tenant TEC (DN-2): del marcador lo eximió que también lo hacía el Operador CAE externo que lo opera en Outbound, y la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec; desde B9-2 exige además rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, así que el Operador CAE externo ya no lo hace",
        ["CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RevocarAutorizacionLectura.RevocarAutorizacionLecturaCommand"] =
            "Lado del Tenant TEC (DN-2): del marcador lo eximió que también lo hacía el Operador CAE externo que lo opera en Outbound, y la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec; desde B9-2 exige además rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, así que el Operador CAE externo ya no lo hace",
        ["CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec.SubirDocumentoRequerimientoTecCommand"] =
            "Lado del Tenant TEC (DN-2): lo hace su Administrador propio o el Operador CAE externo que lo opera en Outbound; con el marcador, la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec",
        ["CaeManager.Application.Inbound.InformacionCentro.AcusarInformacionCentroCommand"] =
            "Lado del Tenant TEC (DN-2, B-29): acusa la Información del Centro su Administrador propio o el Operador CAE externo que lo opera en Outbound (el acuse guarda su Tenant de origen); con el marcador, la guarda lo negaba con papel Outbound. Lo autoriza IAutorizacionInbound con ParticipanteTec y rol efectivo Administrador",
        ["CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador.DeclararPerfilTrabajadorCommand"] =
            "Lado del Tenant TEC (IN-43a2, D-8): lo declara su Administrador o el del Operador CAE externo Outbound; " +
            "lo autorizan ParticipanteTec y el rol efectivo Administrador; la consulta de cartera se conserva como defensa en profundidad, pero con rol Administrador el alcance es total y no recorta",
        // B-09b: el consentimiento único y la revocación por Tenant TCE son del lado del Tenant TEC, como las autorizaciones M1.
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura.DarConsentimientoLecturaCommand"] =
            "Lado del Tenant TEC (DN-2), como ConcederAutorizacionLecturaCommand: lo autoriza IAutorizacionInbound con ParticipanteTec, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC (B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura.RevocarConsentimientoLecturaCommand"] =
            "Lado del Tenant TEC (DN-2), como ConcederAutorizacionLecturaCommand: lo autoriza IAutorizacionInbound con ParticipanteTec, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC (B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce.RevocarLecturaTenantTceCommand"] =
            "Lado del Tenant TEC (DN-2), como ConcederAutorizacionLecturaCommand: lo autoriza IAutorizacionInbound con ParticipanteTec, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC (B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce.RestablecerLecturaTenantTceCommand"] =
            "Lado del Tenant TEC (DN-2), como ConcederAutorizacionLecturaCommand: lo autoriza IAutorizacionInbound con ParticipanteTec, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC (B9-2)",
        // B-09b, PR 2: decidir un contrato de acceso o el par y asignar o retirar Trabajadores también son del lado del Tenant TEC.
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec.DecidirContratoAccesoTecCommand"] =
            "Lado del Tenant TEC (DN-2), como DarConsentimientoLecturaCommand: AutoridadDecisionTenantTec (ParticipanteTec, sin Sesión Privilegiada ni impersonación, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, B9-2); la función de la base repite la cuenta propia",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce.DecidirTenantTceCommand"] =
            "Lado del Tenant TEC (DN-2), como DarConsentimientoLecturaCommand: AutoridadDecisionTenantTec (ParticipanteTec, sin Sesión Privilegiada ni impersonación, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso.AsignarTrabajadorContratoAccesoCommand"] =
            "Lado del Tenant TEC (DN-2), como DarConsentimientoLecturaCommand: AutoridadDecisionTenantTec (ParticipanteTec, sin Sesión Privilegiada ni impersonación, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso.AsignarTrabajadoresContratoAccesoCommand"] =
            "Lado del Tenant TEC (DN-2), como AsignarTrabajadorContratoAccesoCommand: AutoridadDecisionTenantTec (ParticipanteTec, sin Sesión Privilegiada ni impersonación, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, B9-2)",
        ["CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso.RetirarTrabajadorContratoAccesoCommand"] =
            "Lado del Tenant TEC (DN-2), como DarConsentimientoLecturaCommand: AutoridadDecisionTenantTec (ParticipanteTec, sin Sesión Privilegiada ni impersonación, rol efectivo Administrador y cuenta Administrador del propio Tenant TEC, B9-2)",
    };

    private static IReadOnlyList<Type> Comandos() =>
        typeof(ICommandBase).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ICommandBase).IsAssignableFrom(t))
            .ToList();

    private static bool EsDeInbound(Type tipo) => tipo.FullName!.StartsWith(EspacioInbound, StringComparison.Ordinal);

    [Fact]
    public void El_inventario_de_comandos_Inbound_no_esta_vacio()
    {
        // Control positivo del instrumento: si la reflexión dejara de ver los comandos, todo lo de abajo pasaría vacío.
        Comandos().Count(EsDeInbound).Should().BeGreaterThanOrEqualTo(24);
    }

    [Fact]
    public void Todo_comando_de_Inbound_lleva_la_guarda_de_servicio_o_esta_exento_con_motivo()
    {
        var sinMarcador = Comandos()
            .Where(t => EsDeInbound(t) && !typeof(IComandoInbound).IsAssignableFrom(t) && !Exentos.ContainsKey(t.FullName!))
            .Select(t => t.FullName)
            .ToList();

        sinMarcador.Should().BeEmpty(
            "un comando de Inbound sin IComandoInbound se ejecutaría con papel Outbound y sin la línea Inbound vigente; márcalo o exímelo con motivo");
    }

    [Fact]
    public void Los_exentos_existen_no_llevan_el_marcador_y_tienen_motivo()
    {
        var porNombre = Comandos().ToDictionary(t => t.FullName!);

        foreach (var (nombre, motivo) in Exentos)
        {
            porNombre.Should().ContainKey(nombre, "una exención obsoleta se retira");
            typeof(IComandoInbound).IsAssignableFrom(porNombre[nombre]).Should().BeFalse($"{nombre} no es exento si lleva el marcador");
            motivo.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void Ningun_tipo_de_fuera_de_Inbound_lleva_el_marcador()
    {
        typeof(IComandoInbound).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IComandoInbound).IsAssignableFrom(t) && !EsDeInbound(t))
            .Select(t => t.FullName)
            .Should().BeEmpty("el marcador dice que el comando es propio de Inbound");
    }

    [Fact]
    public void La_guarda_por_servicio_esta_en_el_pipeline()
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();

        var behaviors = servicios.Where(d => d.ServiceType == typeof(IPipelineBehavior<,>)).Select(d => d.ImplementationType).ToList();
        var guarda = behaviors.IndexOf(typeof(GuardaPorServicioBehavior<,>));
        guarda.Should().BeGreaterThanOrEqualTo(0, "la guarda tiene que estar registrada");
        guarda.Should().BeGreaterThan(behaviors.IndexOf(typeof(AutorizacionEscrituraBehavior<,>)),
            "después de la autorización de escritura, que decide antes las Sesiones Privilegiadas y el rol");
        guarda.Should().BeGreaterThan(behaviors.IndexOf(typeof(GateComercialTenantBehavior<,>)));
        guarda.Should().BeLessThan(behaviors.IndexOf(typeof(ValidationBehavior<,>)), "antes de llegar al handler");
        behaviors.IndexOf(typeof(AmbitoInboundBehavior<,>)).Should().BeGreaterThan(guarda,
            "el ámbito de petición de Inbound (B-03) se abre después de la guarda por servicio, alrededor del handler");
    }
}
