using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;

/// <summary>Da de alta o actualiza la declaración única del Trabajador en el Tenant TEC (IN-43a2).</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record DeclararPerfilTrabajadorCommand(
    Guid TrabajadorId, string CodigoPuesto, IReadOnlyList<string> CodigosActividades,
    IReadOnlyList<string> CodigosRiesgos, string CodigoConvenio, Guid Version = default) : ICommand<Guid>;

public class DeclararPerfilTrabajadorCommandValidator : AbstractValidator<DeclararPerfilTrabajadorCommand>
{
    // Mismo tope que ObtenerQueSeLePediraInboundQuery para Actividades y riesgos.
    private const int MaximoDeActividadesORiesgos = 100;

    public DeclararPerfilTrabajadorCommandValidator()
    {
        RuleFor(c => c.TrabajadorId).NotEmpty();
        RuleFor(c => c.CodigoPuesto).NotEmpty();
        RuleFor(c => c.CodigosActividades)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .Must(codigos => codigos.Count <= MaximoDeActividadesORiesgos)
            .WithMessage("Demasiadas Actividades.");
        RuleFor(c => c.CodigosRiesgos)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .Must(codigos => codigos.Count <= MaximoDeActividadesORiesgos)
            .WithMessage("Demasiados riesgos.");
        RuleFor(c => c.CodigoConvenio).NotEmpty();
    }
}

public static class DeclararPerfilTrabajadorErrores
{
    // shortcut: mensaje reutilizado de la autorización de lectura hasta que haya un texto propio aprobado, al crear la pantalla del perfil
    public static readonly Error SoloAdministrador = Error.Crear(
        "PerfilTrabajador.SoloAdministrador", AutorizacionLecturaAutoridad.SoloAdministrador.Mensaje);

    public static readonly Error TrabajadorNoEncontrado = Error.Crear(
        "Trabajador.NoEncontrado", "No encontramos este trabajador.");

    public static readonly Error ActividadNoActiva = Error.Crear(
        "PerfilTrabajador.ActividadNoActiva", "Selecciona actividades activas del catálogo de actividades.");

    public static readonly Error RiesgoNoActivo = Error.Crear(
        "PerfilTrabajador.RiesgoNoActivo", "Selecciona riesgos activos del catálogo de riesgos.");

    public static readonly Error Conflicto = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto, "Otra persona ha cambiado este perfil a la vez. Vuelve a abrirlo.");

    public static Error Invalido(string mensaje) => Error.Crear("PerfilTrabajador.Invalido", mensaje);
}

public class DeclararPerfilTrabajadorCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUserService,
    IAlcanceDatosService alcanceDatos,
    IPerfilTrabajadorRepository repositorio,
    IUnitOfWork unitOfWork) : IRequestHandler<DeclararPerfilTrabajadorCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(DeclararPerfilTrabajadorCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.SoloAdministrador);

        // El rol efectivo Administrador tiene acceso total. Se conserva la consulta de cartera como defensa en profundidad.
        if (!await repositorio.ExisteTrabajadorDelTenantAsync(request.TrabajadorId, cancellationToken)
            || !await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);

        PerfilTrabajador declaracion;
        try
        {
            declaracion = PerfilTrabajador.Declarar(
                request.TrabajadorId, request.CodigoPuesto, request.CodigosActividades, request.CodigosRiesgos, request.CodigoConvenio);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Invalido(ex.Message));
        }

        if (!await repositorio.ActividadesActivasAsync(declaracion.CodigosActividades, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.ActividadNoActiva);

        if (!await repositorio.RiesgosActivosAsync(declaracion.CodigosRiesgos, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);

        var existente = await repositorio.ObtenerAsync(request.TrabajadorId, cancellationToken);
        if (existente is not null)
        {
            if (ConcurrenciaOptimista.Verificar(existente, request.Version, "este perfil") is { } conflicto)
                return Result.Fallo<Guid>(conflicto);

            existente.Actualizar(declaracion.CodigoPuesto, declaracion.CodigosActividades,
                declaracion.CodigosRiesgos, declaracion.CodigoConvenio);
        }
        else
        {
            if (request.Version != Guid.Empty)
                return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
            repositorio.Agregar(declaracion);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (existente is null && ex.InnerException is DbException { SqlState: "23505" })
        {
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        }

        return Result.Exito((existente ?? declaracion).Id);
    }
}
