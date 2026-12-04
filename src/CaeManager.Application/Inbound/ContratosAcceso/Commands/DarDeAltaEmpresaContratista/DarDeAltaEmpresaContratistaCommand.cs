using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;

/// <summary>La Empresa contratista que queda elegida tras el alta: la recién creada o la que ya había con ese CIF.</summary>
/// <param name="Reutilizada">true si el CIF ya era de una Empresa contraparte del Tenant y no se ha creado ninguna.</param>
public sealed record EmpresaContratistaDadaDeAlta(Guid Id, string RazonSocial, string? Cif, bool Reutilizada);

/// <summary>
/// Alta mínima de una Empresa contratista de Inbound (B-06): CIF (o DNI o NIE de un autónomo) y razón social. Independiente
/// del alta del contrato de acceso: la usa el paso 1 de ese alta y la podrá usar cualquier otra pantalla de Inbound.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record DarDeAltaEmpresaContratistaCommand(string Cif, string RazonSocial)
    : ICommand<EmpresaContratistaDadaDeAlta>, IComandoInbound;

public class DarDeAltaEmpresaContratistaCommandValidator : AbstractValidator<DarDeAltaEmpresaContratistaCommand>
{
    public DarDeAltaEmpresaContratistaCommandValidator()
    {
        RuleFor(c => c.Cif).NotEmpty().WithMessage("La identificación fiscal es obligatoria.");
        RuleFor(c => c.Cif)
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida)
            .When(c => !string.IsNullOrWhiteSpace(c.Cif));

        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");
    }
}

/// <summary>
/// Q-2: si el CIF ya es de una Empresa contraparte sin baja del Tenant actual que el Gestor CAE puede elegir
/// (<see cref="AlcanceEmpresasContratistas"/>), se reutiliza esa (su razón social manda, la escrita no la cambia) y no se crea
/// nada; si no, se crea una Empresa contraparte sin rol CAE en la fila (<see cref="Empresa.CrearComoContraparte"/>). La búsqueda
/// por CIF es la de los índices únicos de Empresa, solo en el Tenant propietario actual
/// (<see cref="IEmpresaRepository.ObtenerDuplicadaPorCifAsync"/>, con la RLS de <c>Empresas</c> debajo): una Empresa de otro
/// Tenant con el mismo CIF ni se ve ni se reutiliza, y esta alta crea la propia del Tenant.
/// <para>
/// Un CIF que ya es de una Empresa del Tenant que el Gestor CAE no puede elegir (un Cliente empresarial o una Subcontrata fuera
/// de su cartera o, con papel Inbound, de Outbound) no devuelve su Id, su razón social ni si está de baja: responde lo mismo que
/// el alta de Empresa de Outbound ante un CIF repetido (<see cref="DuplicadosEmpresa.ErrorDuplicado"/>), porque el índice único
/// impide crear otra. Con la razón social, igual: si choca con una Empresa que no puede elegir, el error de razón social repetida
/// no dice si está de baja.
/// </para>
/// <para>
/// Dos altas a la vez con el mismo CIF: la segunda choca al guardar con <c>IX_Empresas_TenantId_Cif</c> o, si la base mira antes
/// la razón social, con <c>IX_Empresas_TenantId_RazonSocial</c> (<see cref="DatoEmpresaDuplicadoException"/>). Relee por CIF la
/// Empresa que acaba de crear la primera y la trata igual que si ya hubiera estado (normalmente, reutilizarla). Si no hay
/// ninguna con ese CIF y el choque es de razón social, la razón social es de otra Empresa con otro CIF: responde el error de
/// razón social del campo.
/// </para>
/// Pide la misma capacidad que el alta del contrato de acceso (<see cref="CapacidadInbound.GestionarInbound"/>). No crea ni
/// cambia invitaciones ni vincula Tenant TEC alguno.
/// </summary>
public class DarDeAltaEmpresaContratistaCommandHandler(
    IEmpresaRepository repositorio, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    IEmpresasQueryContext empresasContext, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService)
    : IRequestHandler<DarDeAltaEmpresaContratistaCommand, Result<EmpresaContratistaDadaDeAlta>>
{
    /// <summary>El CIF es el de la Empresa propia del Tenant: la Empresa contratista es siempre otra Empresa.</summary>
    public const string CodigoEsEmpresaPropia = "EmpresaContratista.EsEmpresaPropia";

    public async Task<Result<EmpresaContratistaDadaDeAlta>> Handle(
        DarDeAltaEmpresaContratistaCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(AutorizacionInboundErrores.SinCapacidad);

        var idsElegibles = await AlcanceEmpresasContratistas.IdsElegiblesAsync(
            alcanceDatos, currentUserService, contratosContext.ContratosAcceso, cancellationToken);

        var existente = await repositorio.ObtenerDuplicadaPorCifAsync(request.Cif, cancellationToken: cancellationToken);
        if (existente is not null)
            return await ResolverExistenteAsync(existente, idsElegibles, cancellationToken);

        // Los dos pasos de CrearEmpresaCommand: la regla de alta (activa, sin distinguir mayúsculas) y lo que rechazaría
        // IX_Empresas_TenantId_RazonSocial (bajas incluidas, con su error que pide restaurarla).
        var razonSocial = request.RazonSocial.Trim();
        if (await repositorio.ExisteConRazonSocialAsync(razonSocial, cancellationToken: cancellationToken))
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false));
        if (await ErrorDeRazonSocialAsync(razonSocial, idsElegibles, cancellationToken) is { } razonSocialDuplicada)
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(razonSocialDuplicada);

        var empresa = Empresa.CrearComoContraparte(razonSocial, request.Cif);
        repositorio.Agregar(empresa);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DatoEmpresaDuplicadoException choque)
        {
            // Otra alta guardó antes: el contexto ya descartó la fila fallida y se lee la que ganó.
            var ganadora = await repositorio.ObtenerDuplicadaPorCifAsync(request.Cif, cancellationToken: cancellationToken);
            if (ganadora is not null)
                return await ResolverExistenteAsync(ganadora, idsElegibles, cancellationToken);
            if (choque.EsRazonSocial)
                return Result.Fallo<EmpresaContratistaDadaDeAlta>(
                    await ErrorDeRazonSocialAsync(razonSocial, idsElegibles, cancellationToken)
                    ?? DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false));
            throw;
        }

        return Result.Exito(new EmpresaContratistaDadaDeAlta(empresa.Id, empresa.RazonSocial, empresa.Cif, Reutilizada: false));
    }

    /// <summary>
    /// Lo que rechazaría <c>IX_Empresas_TenantId_RazonSocial</c> (<see cref="DuplicadosEmpresa.ComprobarRazonSocialAsync"/>), con
    /// la misma regla de visibilidad que el CIF: solo se dice que está de baja si el Gestor CAE puede elegir esa Empresa.
    /// </summary>
    private async Task<Error?> ErrorDeRazonSocialAsync(
        string razonSocial, IReadOnlyList<Guid>? idsElegibles, CancellationToken cancellationToken)
    {
        var duplicada = await repositorio.ObtenerDuplicadaPorRazonSocialAsync(razonSocial, cancellationToken: cancellationToken);
        if (duplicada is null)
            return null;

        var dadaDeBaja = duplicada.EstaEliminado
            && await AlcanceEmpresasContratistas.EsElegibleAsync(duplicada, idsElegibles, empresasContext.RelacionesEmpresariales, cancellationToken);
        return DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja);
    }

    private async Task<Result<EmpresaContratistaDadaDeAlta>> ResolverExistenteAsync(
        Empresa existente, IReadOnlyList<Guid>? idsElegibles, CancellationToken cancellationToken)
    {
        // Primero el alcance: de una Empresa que el Gestor CAE no puede elegir no se dice ni si está de baja ni si es la propia.
        if (!await AlcanceEmpresasContratistas.EsElegibleAsync(existente, idsElegibles, empresasContext.RelacionesEmpresariales, cancellationToken))
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: false));

        if (existente.EstaEliminado)
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: true));

        // El CIF de la Empresa propia del Tenant: la Empresa contratista es siempre otra Empresa.
        if (existente.EsPropia)
            return Result.Fallo<EmpresaContratistaDadaDeAlta>(Error.Crear(
                CodigoEsEmpresaPropia,
                "Esta identificación fiscal es la de tu propia Empresa; una Empresa contratista es otra Empresa."));

        return Result.Exito(new EmpresaContratistaDadaDeAlta(existente.Id, existente.RazonSocial, existente.Cif, Reutilizada: true));
    }
}