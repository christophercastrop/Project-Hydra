using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Clientes.Commands.GuardarPlataformaCaeCliente;

/// <summary>
/// Alta o edición (upsert) de la Plataforma CAE de un Cliente empresarial: nombre, dirección
/// del portal y código de cliente. Modal «Editar plataforma CAE» de Cliente 360 (maqueta del
/// 17-10). No toca credenciales: el usuario y la contraseña de cada Empresa los guarda
/// <c>GuardarAccesoPlataformaCaeCommand</c>.
///
/// <para>
/// Roles: <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/> deniega a Consulta,
/// al Usuario de Cliente y a toda Sesión Privilegiada (impersonación incluida). El handler
/// añade la cartera: el Cliente empresarial tiene que estar en el ámbito efectivo del usuario
/// y quien escribe tiene que operar desde el lado de gestión. Y la Empresa tiene que ser hoy
/// Cliente empresarial de una Empresa propia: posición cliente de al menos una Relación
/// Empresarial vigente cuya proveedora sea propia. Sin eso no hay a quién acreditar en la plataforma.
/// </para>
///
/// <para>
/// <c>Version</c> es la que la caja leyó (<c>PlataformaCaeClienteDto.Version</c>). Es anulable porque el Command
/// es un alta o edición según exista la fila: el alta va sin ella, y una edición sin ella (o con
/// <see cref="Guid.Empty"/>) se rechaza como conflicto en vez de pisar lo guardado.
/// </para>
///
/// <para>
/// La dirección, como en <c>EditarCanalGestionCommand</c>: la lectura no devuelve una que pueda llevar credenciales, así que una
/// edición solo la toca con <c>CambiarUrlPortal</c>; sin él se conserva la guardada, y con él y <c>UrlPortal</c> vacío se borra.
/// En un alta se guarda siempre la recibida. Una dirección con credenciales se rechaza (<c>CredencialesEnUrl</c>).
/// </para>
/// </summary>
[AreaDelEncargo("Clientes")]
public record GuardarPlataformaCaeClienteCommand(Guid ClienteEmpresarialId, string Nombre, string? UrlPortal, string? CodigoCliente, Guid? Version = null,
    bool CambiarUrlPortal = false) : ICommand
{
    /// <summary>Otra persona registró la plataforma a la vez (índice único): la caja vuelve a leer lo guardado.</summary>
    public const string CodigoConflicto = "PlataformaCae.Conflicto";
}

public class GuardarPlataformaCaeClienteCommandValidator : AbstractValidator<GuardarPlataformaCaeClienteCommand>
{
    public GuardarPlataformaCaeClienteCommandValidator()
    {
        RuleFor(c => c.ClienteEmpresarialId).NotEmpty();
        // null representa el alta; una edición nunca puede usar Guid.Empty para omitir la comprobación.
        RuleFor(c => c.Version).NotEqual(Guid.Empty).When(c => c.Version.HasValue);
        RuleFor(c => c.Nombre).NotEmpty().WithMessage("Indica la plataforma.")
            .MaximumLength(PlataformaCaeClienteEmpresarial.LongitudMaximaNombre);
        // Primero la longitud: así la comprobación de credenciales nunca recorre un texto sin límite.
        RuleFor(c => c.UrlPortal)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(PlataformaCaeClienteEmpresarial.LongitudMaximaUrlPortal)
            .Must(url => !CredencialesEnUrl.Contiene(url)).WithMessage(CredencialesEnUrl.MensajeDeRechazo)
            .Must(url => string.IsNullOrWhiteSpace(url) || PlataformaCaeClienteEmpresarial.EsUrlDePortalValida(url.Trim()))
            .WithMessage("La dirección del portal debe empezar por https:// o http://.");
        RuleFor(c => c.CodigoCliente).MaximumLength(PlataformaCaeClienteEmpresarial.LongitudMaximaCodigoCliente);
    }
}

public class GuardarPlataformaCaeClienteCommandHandler(
    IEmpresaRepository empresaRepositorio,
    IEmpresasQueryContext empresasContext,
    IPlataformaCaeClienteEmpresarialRepository plataformaRepositorio,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<GuardarPlataformaCaeClienteCommand, Result>
{
    private static readonly Error NoEncontrado = Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente.");

    public async Task<Result> Handle(GuardarPlataformaCaeClienteCommand request, CancellationToken cancellationToken)
    {
        // Fuera de la cartera se responde como si no existiera (Issue #18).
        var cliente = await empresaRepositorio.ObtenerPorIdAsync(request.ClienteEmpresarialId, cancellationToken);
        if (cliente is null
            || !await alcanceDatos.ClienteVisibleAsync(cliente.Id, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(NoEncontrado);

        // Relación vigente cuya proveedora es una Empresa propia: la misma condición que el mensaje
        // de error, y la que aplican los accesos (una relación entre dos Empresas ajenas no cuenta).
        var esClienteDeUnaPropia = await (
            from r in empresasContext.RelacionesEmpresariales
            where r.ClienteId == cliente.Id && r.VigenciaHasta == null
            join proveedora in empresasContext.Empresas.Where(e => e.EsPropia) on r.ProveedoraId equals proveedora.Id
            select r.Id).AnyAsync(cancellationToken);
        if (!esClienteDeUnaPropia)
            return Result.Fallo(Error.Crear(
                "PlataformaCae.SinRelacionVigente", "Esta Empresa no es hoy Cliente de ninguna Empresa propia."));

        var plataforma = await plataformaRepositorio.ObtenerPlataformaAsync(cliente.Id, cancellationToken);
        if (plataforma is null)
        {
            plataformaRepositorio.AgregarPlataforma(
                new PlataformaCaeClienteEmpresarial(cliente.Id, request.Nombre, request.UrlPortal, request.CodigoCliente));
        }
        else
        {
            // La fila pudo aparecer desde que se abrió el alta. Sin versión no se convierte en una edición ciega.
            if (request.Version is null || request.Version == Guid.Empty)
                return Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto,
                    "La plataforma ya está registrada. Vuelve a abrirla para ver los cambios y aplica los tuyos de nuevo."));
            if (ConcurrenciaOptimista.Verificar(plataforma, request.Version.Value, "esta plataforma CAE") is { } conflicto)
                return Result.Fallo(conflicto);
            var urlPortal = request.CambiarUrlPortal ? request.UrlPortal : plataforma.UrlPortal;
            plataforma.Actualizar(request.Nombre, urlPortal, request.CodigoCliente);
        }

        return await plataformaRepositorio.GuardarCambiosAsync(cancellationToken)
            ? Result.Exito()
            : Result.Fallo(Error.Crear(
                GuardarPlataformaCaeClienteCommand.CodigoConflicto, "Otra persona acaba de registrar la plataforma de este Cliente. Cierra y vuelve a abrirla para ver lo guardado."));
    }
}
