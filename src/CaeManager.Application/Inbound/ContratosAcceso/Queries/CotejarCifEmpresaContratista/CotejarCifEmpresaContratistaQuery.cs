using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;

/// <summary>Lo que el cotejo puede contar de un Tenant TEC: razón social (declarada por él, editable) y CIF. Nada más.</summary>
public sealed record CoincidenciaCifDto(string RazonSocial, string Cif);

/// <summary>
/// El resultado de un cotejo admitido. <see cref="Coincidencia"/> es <c>null</c> en una sola forma de «sin coincidencia», que
/// no distingue entre «no existe», «existe pero no se revela» (autónomo con DNI o NIE, Tenant TEC suspendido) y «no participa».
/// </summary>
public sealed record CotejoCifEmpresaContratistaDto(CoincidenciaCifDto? Coincidencia)
{
    public static CotejoCifEmpresaContratistaDto SinCoincidencia { get; } = new((CoincidenciaCifDto?)null);
}

/// <summary>Errores del cotejo de CIF que no son la denegación de <see cref="AutorizacionInboundErrores.SinCapacidad"/>.</summary>
public static class CotejoCifErrores
{
    /// <summary>
    /// Uno de los dos límites de la decisión de Chris del 2026-12-02 (30 por Usuario y hora, 200 por Tenant TCE al día). No
    /// dice cuál ni si el CIF existía: la función rechaza antes de buscar.
    /// </summary>
    public static readonly Error LimiteSuperado = Error.Crear(
        "CotejoCif.LimiteSuperado", "Se ha alcanzado el límite de cotejos de CIF. Inténtalo más tarde.");
}

/// <summary>
/// Cotejo del CIF que escribe la Gestora CAE del Tenant TCE al dar de alta una Empresa contratista (B-07b; Q-2 y decisión de
/// Chris del 2026-12-02 sobre B-07): dice si ese CIF ya tiene un Tenant TEC en TALVEG y, si lo tiene, devuelve solo razón
/// social y CIF para autorrellenar. No vincula nada ni crea nada: el alta y la vinculación siguen siendo actos aparte.
/// <para>
/// Es una <see cref="IConsultaSujetaAlBloqueoDeEscritura"/> (decisión de Chris del 2026-12-03): un Tenant TCE cuyas
/// escrituras están bloqueadas por su estado (suspensión o solo lectura comercial, suspensión operativa, o la suspensión
/// del Tenant de origen del Actor real) no puede dar el alta, así que tampoco coteja. Lo decide
/// <see cref="GateComercialTenantBehavior{TRequest,TResponse}"/> con la misma regla que para el alta y antes del handler:
/// no se llama a la función, no queda traza en <c>ConsultasCifInbound</c> y no cuenta para los límites.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CotejarCifEmpresaContratistaQuery(string Cif)
    : IRequest<Result<CotejoCifEmpresaContratistaDto>>, IConsultaSujetaAlBloqueoDeEscritura;

/// <summary>
/// Con el mismo criterio que el alta (<c>DarDeAltaEmpresaContratistaCommandValidator</c>): DNI, NIE o NIF de empresa con su
/// dígito de control, pero sobre el valor normalizado, que es el que llega a la función. Así un número de soporte de la TIE
/// (que <see cref="ValidadorIdentificacion.Analizar"/> da por válido) no pasa y no provoca el 22023 de la función.
/// </summary>
public class CotejarCifEmpresaContratistaQueryValidator : AbstractValidator<CotejarCifEmpresaContratistaQuery>
{
    public CotejarCifEmpresaContratistaQueryValidator()
    {
        RuleFor(c => c.Cif).NotEmpty().WithMessage("La identificación fiscal es obligatoria.");
        RuleFor(c => c.Cif)
            .Must(cif => ValidadorIdentificacion.EsIdentificacionFiscalValida(ValidadorIdentificacion.Normalizar(cif)))
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida)
            .When(c => !string.IsNullOrWhiteSpace(c.Cif));
    }
}

/// <summary>
/// Autoridad, en este orden y antes de llamar a la función:
/// <list type="number">
/// <item>La capacidad del alta de una Empresa contratista (<see cref="CapacidadInbound.GestionarInbound"/>, la de
/// <c>DarDeAltaEmpresaContratistaCommand</c>). Sin ella, <see cref="AutorizacionInboundErrores.SinCapacidad"/>.</item>
/// <item>La línea Inbound vigente del Tenant activo, con el criterio de <see cref="LineaInboundVigenteQuery"/>, que es el del
/// gate de la función. Un Tenant TEC sin Producto Contratado de Inbound puede tener la capacidad (su Administrador en su
/// propio Tenant), pero no es un Tenant TCE: recibe la misma denegación, sin cotejo, sin traza y sin contar.</item>
/// </list>
/// La función repite las dos cosas que le tocan (contexto firmado y línea Inbound vigente) y la aplicación no se fía de
/// sí misma: su 42501 también es <see cref="AutorizacionInboundErrores.SinCapacidad"/>.
/// <para>
/// El CIF se normaliza aquí con <see cref="ValidadorIdentificacion.Normalizar"/>, que es lo que espera la función. Si llega
/// sin forma de identificación fiscal (el validador del pipeline ya lo rechaza; esto es la defensa si se llama sin él) no se
/// llama a la función y la respuesta es «sin coincidencia», sin revelar nada. Un DNI o NIE sí se coteja: la función no
/// devuelve nada para un autónomo, pero traza el cotejo y lo cuenta para los límites, como B-07a decidió.
/// </para>
/// <para>
/// No mira la cartera: no lee filas del Tenant activo, solo pregunta por un CIF que escribe quien da el alta, y cualquier
/// Gestor CAE con la capacidad del alta puede darla (la cartera solo decide qué Empresa ya existente se reutiliza).
/// </para>
/// </summary>
public class CotejarCifEmpresaContratistaQueryHandler(
    IAutorizacionInbound autorizacionInbound, ISender sender, ICotejoCifInbound cotejo)
    : IRequestHandler<CotejarCifEmpresaContratistaQuery, Result<CotejoCifEmpresaContratistaDto>>
{
    public async Task<Result<CotejoCifEmpresaContratistaDto>> Handle(
        CotejarCifEmpresaContratistaQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<CotejoCifEmpresaContratistaDto>(AutorizacionInboundErrores.SinCapacidad);

        if (!await sender.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo<CotejoCifEmpresaContratistaDto>(AutorizacionInboundErrores.SinCapacidad);

        var cif = ValidadorIdentificacion.Normalizar(request.Cif);
        if (cif is null || !ValidadorIdentificacion.EsIdentificacionFiscalValida(cif))
            return Result.Exito(CotejoCifEmpresaContratistaDto.SinCoincidencia);

        var respuesta = await cotejo.CotejarAsync(cif, cancellationToken);
        return respuesta.Resultado switch
        {
            ResultadoCotejoCif.Coincidencia when respuesta is { RazonSocial: { } razonSocial, Cif: { } cifTec } =>
                Result.Exito(new CotejoCifEmpresaContratistaDto(new CoincidenciaCifDto(razonSocial, cifTec))),
            ResultadoCotejoCif.LimiteSuperado => Result.Fallo<CotejoCifEmpresaContratistaDto>(CotejoCifErrores.LimiteSuperado),
            ResultadoCotejoCif.Denegado => Result.Fallo<CotejoCifEmpresaContratistaDto>(AutorizacionInboundErrores.SinCapacidad),
            _ => Result.Exito(CotejoCifEmpresaContratistaDto.SinCoincidencia),
        };
    }
}
