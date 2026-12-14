using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;

/// <summary>
/// D3 (decisiones de Chris del 2026-11-19): el Actor de Plataforma TALVEG marca el Tenant activo como Tenant TEC
/// participante (<c>Tenants.EsParticipanteTec</c>), y desde entonces Outbound queda cerrado para él mientras no tenga una
/// línea Outbound vigente (<see cref="Comercial.LineaOutbound.IOutboundCerradoTenantTec"/>). Es el único escritor de
/// producción del marcador: <c>UnicoEscritorDeEsParticipanteTecTests</c> fija que <see cref="Tenant.MarcarComoParticipanteTec"/>
/// solo se llama desde aquí y desde la siembra de demostración <c>ParticipanteTecDemoSeeder</c> (los Tenants TEC de la siembra
/// Inbound, en Development o por el modo de CLI de staging), y el trigger <c>proteger_es_participante_tec</c> impide que el
/// runtime cambie la columna.
///
/// <para>
/// <b>CIF del Tenant propietario</b> (DN-1, decisión de Chris del 2026-12-05, opción 1): al marcarlo, el Actor de Plataforma
/// TALVEG verifica y declara el CIF o NIF del Tenant propietario. El comando exige que coincida, tras normalizarlo,
/// con el de la única Empresa propia viva del Tenant objetivo antes de marcarlo y escribirlo en
/// <c>CifsPropietarioTenant</c>, la fila por la que un contrato de acceso se vincula después al Tenant TEC por su CIF. Marca y
/// CIF van en una sola transacción (<see cref="ITransaccionDeComando"/>): si el CIF ya consta como el de otro Tenant
/// propietario (índice único de <c>Cif</c>, DM-5) o este Tenant ya tiene uno declarado, el comando falla y no guarda nada, ni
/// la marca ni el CIF. La unicidad la decide la base, no una lectura: <c>cae_app_aprovisionamiento</c> no lee la tabla.
/// Un Tenant ya marcado sin CIF (los anteriores a esta decisión; no hay relleno masivo) recibe el CIF con el mismo comando;
/// uno ya marcado y con CIF falla, porque cambiar el CIF ya declarado no tiene regla de producto. La auditoría de la
/// verificación (qué Tenant, quién y cuándo; el CIF va enmascarado, nunca en claro) es el registro «Creado» de
/// <c>CifPropietarioTenant</c> que <c>AuditoriaInterceptor</c> escribe en la misma transacción, con el Actor real y la vía
/// de la Sesión Privilegiada, como el resto de comandos de Plataforma.
/// </para>
///
/// <para>
/// <b>Autorización</b>, como <c>ContratarLineaInboundCommand</c>: solo dentro de una Sesión Privilegiada con la capacidad
/// <see cref="CapacidadPrivilegio.Aprovisionamiento"/> sobre el Tenant activo, con camino de escritura y sin impersonación.
/// Nunca el rol efectivo: un Administrador del propio Tenant no se pone el marcador ni declara su CIF. Por ser
/// <see cref="IComandoDeAprovisionamiento"/>, el handler escribe como <c>cae_app_aprovisionamiento</c>, que solo puede
/// actualizar esa columna de <c>Tenants</c> (GRANT por columna de la migración de D3) e insertar en
/// <c>CifsPropietarioTenant</c> la fila del Tenant del contexto firmado (política
/// <c>aprovisionamiento_declara_cif_del_tenant</c>).
/// </para>
///
/// <para>
/// Sin inverso y sin endpoint. Lo invoca la pantalla de Plataforma AcreditarTenantTec. No comprueba que el
/// Tenant no sea el de plataforma: la Sesión Privilegiada no se abre sobre él (ReglaTenantObjetivoAjeno).
/// </para>
/// </summary>
/// <param name="CifPropietario">El CIF o NIF del Tenant propietario que declara el Actor de Plataforma TALVEG.</param>
[AreaDelEncargo("Tenants")]
public record MarcarTenantComoParticipanteTecCommand(string CifPropietario) : ICommand, IComandoDeAprovisionamiento;

public class MarcarTenantComoParticipanteTecCommandValidator : AbstractValidator<MarcarTenantComoParticipanteTecCommand>
{
    public MarcarTenantComoParticipanteTecCommandValidator()
    {
        RuleFor(c => c.CifPropietario)
            .Must(CifPropietarioTenant.EsValido)
            .WithMessage(ErroresMarcarParticipanteTec.CifNoValido.Mensaje);
    }
}

public static class ErroresMarcarParticipanteTec
{
    public static readonly Error NoAutorizado = Error.Crear(
        "ParticipanteTec.NoAutorizado",
        "Solo una sesión de aprovisionamiento de la plataforma sobre esta organización puede marcarla como empresa contratista participante.");

    public static readonly Error CifNoValido = Error.Crear(
        "ParticipanteTec.CifNoValido", "Indica un CIF o NIF válido de la organización.");

    public static readonly Error CifNoCoincideConEmpresaPropia = Error.Crear(
        "ParticipanteTec.CifNoCoincideConEmpresaPropia",
        "Comprueba que la organización tenga una sola empresa propia activa y que el CIF o NIF coincida con el de su ficha.");

    public static readonly Error CifYaDeclarado = Error.Crear(
        "ParticipanteTec.CifYaDeclarado",
        "Ese CIF ya consta como el de una organización. No se ha guardado nada.");

    public static readonly Error CifYaDeclaradoEnLaOrganizacion = Error.Crear(
        "ParticipanteTec.CifYaDeclaradoEnLaOrganizacion",
        "Esta organización ya tiene un CIF declarado y no se puede cambiar desde aquí. No se ha guardado nada.");
}

public class MarcarTenantComoParticipanteTecCommandHandler(
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    ITenantRepository tenantRepository,
    ICifPropietarioTenantRepository cifsPropietario,
    ITransaccionDeComando transaccion)
    : IRequestHandler<MarcarTenantComoParticipanteTecCommand, Result>
{
    public async Task<Result> Handle(MarcarTenantComoParticipanteTecCommand request, CancellationToken cancellationToken)
    {
        // La autoridad va antes que cualquier lectura. ObtenerAsync y no RevalidarAsync, por lo mismo que
        // ContratarLineaInboundCommand: el handler corre ya bajo cae_app_aprovisionamiento, que no lee las tablas de
        // sesiones; la revalidación la hizo ElevacionEscrituraAprovisionamientoBehavior antes de elevar (misma ventana
        // declarada que el resto de comandos de aprovisionamiento).
        if (tenantActual.TenantId is not { } tenantId
            || await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not { } sesion
            || sesion.Capacidad != CapacidadPrivilegio.Aprovisionamiento
            || !sesion.TieneCaminoDeEscritura
            || sesion.TenantObjetivoId != tenantId
            || sesion.UsuarioSimuladoId is not null)
            return Result.Fallo(ErroresMarcarParticipanteTec.NoAutorizado);

        // Se repite lo del validador: el handler no depende de que el pipeline lo haya ejecutado, y el dominio lanza en
        // vez de devolver un fallo.
        if (!CifPropietarioTenant.EsValido(request.CifPropietario))
            return Result.Fallo(ErroresMarcarParticipanteTec.CifNoValido);

        // La lectura va dentro de la operación: ITransaccionDeComando puede repetirla en un reintento.
        return await transaccion.EjecutarAsync(async ct =>
        {
            // El mismo error si el Tenant ya no está: quien llega aquí ya tiene la sesión sobre él, y no hay nada que
            // marcar. La fila que se escribe tiene que ser la del Tenant de la elevación de Aprovisionamiento abierta:
            // Tenants no tiene RLS y el GRANT UPDATE ("EsParticipanteTec") a cae_app_aprovisionamiento no limita por fila,
            // así que la base no impide marcar otro Tenant. Lo impide esta comparación, que falla cerrado; el Tenant activo
            // es una coordenada de contexto, no autoridad. El CIF sí lo acota la base: la política de INSERT de
            // CifsPropietarioTenant solo admite la fila del Tenant del contexto firmado.
            var tenant = await tenantRepository.ObtenerPorIdAsync(tenantId, ct);
            if (tenant is null || tenant.Id != sesion.TenantObjetivoId)
                return Result.Fallo(ErroresMarcarParticipanteTec.NoAutorizado);

            var declaracion = CifPropietarioTenant.Declarar(tenant.Id, request.CifPropietario);
            if (!await cifsPropietario.CoincideConEmpresaPropiaAsync(declaracion, ct))
                return Result.Fallo(ErroresMarcarParticipanteTec.CifNoCoincideConEmpresaPropia);

            if (!tenant.EsParticipanteTec)
                tenant.MarcarComoParticipanteTec();

            // Un solo guardado para la marca, el CIF y sus registros de auditoría. Si una clave única lo rechaza, el
            // fallo hace que ITransaccionDeComando deshaga y vacíe el contexto: la marca tampoco queda.
            return await cifsPropietario.GuardarDeclarandoAsync(declaracion, ct) switch
            {
                ResultadoDeclaracionCifPropietario.Declarado => Result.Exito(),
                ResultadoDeclaracionCifPropietario.CifYaDeclarado => Result.Fallo(ErroresMarcarParticipanteTec.CifYaDeclarado),
                _ => Result.Fallo(ErroresMarcarParticipanteTec.CifYaDeclaradoEnLaOrganizacion),
            };
        }, cancellationToken);
    }
}
