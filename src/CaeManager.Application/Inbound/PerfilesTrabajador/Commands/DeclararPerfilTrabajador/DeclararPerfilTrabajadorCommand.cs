using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;

/// <summary>
/// Da de alta o cambia la declaración única del Trabajador en el Tenant TEC (IN-43a2).
/// <para>
/// <b>Vigencia (IN-43b, P-6 y D-1).</b> La primera declaración vale desde hoy; un cambio guarda la versión de mañana, o
/// sustituye la de mañana si ya la había, y nunca toca la versión vigente hoy (<see cref="PerfilTrabajador.Cambiar"/>). La
/// <c>Version</c> que se compara es la de la última versión, la que ve quien edita.
/// </para>
/// <para>
/// <b>Señal (IN-43b, B-12).</b> Solo si el alta o la actualización se guardan, se emite la señal sin datos
/// <c>PerfilTrabajadorCambiado</c> con el id del Trabajador (<see cref="ISenalizadorInbound"/>): llega a los Tenants TCE que
/// leerían ese perfil por el contrato, que calcula la función, y nunca al Tenant TEC. Si la señal falla, el perfil guardado
/// no se deshace. Es el único punto que escribe el perfil; la purga por anonimización lo borra sin señal, porque la lectura y
/// la señal excluyen al Trabajador anonimizado.
/// </para>
/// </summary>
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
    IUnitOfWork unitOfWork,
    ISenalizadorInbound senalizador,
    TimeProvider reloj,
    ILogger<DeclararPerfilTrabajadorCommandHandler> logger) : IRequestHandler<DeclararPerfilTrabajadorCommand, Result<Guid>>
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

        var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
        PerfilTrabajador declaracion;
        try
        {
            declaracion = PerfilTrabajador.Declarar(
                request.TrabajadorId, request.CodigoPuesto, request.CodigosActividades, request.CodigosRiesgos, request.CodigoConvenio, hoy);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Invalido(ex.Message));
        }

        if (!await repositorio.ActividadesActivasAsync(declaracion.CodigosActividades, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.ActividadNoActiva);

        if (!await repositorio.RiesgosActivosAsync(declaracion.CodigosRiesgos, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);

        // La versión que se guarda: la primera (desde hoy), una nueva desde mañana o la de mañana sustituida (P-6, D-1).
        PerfilTrabajador guardada;
        var ultima = await repositorio.ObtenerUltimaAsync(request.TrabajadorId, cancellationToken);
        if (ultima is not null)
        {
            if (ConcurrenciaOptimista.Verificar(ultima, request.Version, "este perfil") is { } conflicto)
                return Result.Fallo<Guid>(conflicto);

            var nueva = ultima.Cambiar(declaracion.CodigoPuesto, declaracion.CodigosActividades,
                declaracion.CodigosRiesgos, declaracion.CodigoConvenio, hoy);
            if (nueva is not null)
                repositorio.Agregar(nueva);
            guardada = nueva ?? ultima;
        }
        else
        {
            if (request.Version != Guid.Empty)
                return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
            repositorio.Agregar(declaracion);
            guardada = declaracion;
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (guardada != ultima && ex.InnerException is DbException { SqlState: "23505" })
        {
            // Otra declaración dio de alta a la vez la misma versión (la primera, o la de mañana).
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        }
        catch (DbUpdateException ex) when (guardada == ultima && ex.InnerException is DbException { SqlState: "23514" })
        {
            // La versión de mañana que se sustituía ya ha empezado en la base (medianoche entre el reloj de la aplicación y
            // now()), y el disparador de D-1 la protege; o el Trabajador se anonimizó entre la comprobación y el guardado. En
            // los dos casos, lo que se editaba ya no es lo que hay: se vuelve a abrir.
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        }

        var perfilId = guardada.Id;
        // shortcut: con P-6 la señal sale el día en que se guarda y el cambio vale desde mañana, así que quien la procese hoy
        // relee la versión de hoy, y el día en que empieza la versión nueva no sale ninguna; mejorarlo en la PR 2b-2 de IN-43b,
        // con el primer consumidor, con una señal (o un barrido diario) el día en que empieza cada versión.
        await SenalarAsync(request.TrabajadorId, perfilId);
        return Result.Exito(perfilId);
    }

    /// <summary>
    /// IN-43b: con el perfil ya guardado, avisa a los Tenants TCE que lo leen (la función decide cuáles). La señal es un aviso
    /// idempotente y no el dato, así que un fallo no deshace el perfil: se registra con el id del perfil, que no es un dato
    /// personal, y nada más. Va sin el token de la petición, como la de <c>SubirDocumentoRequerimientoTecCommandHandler</c>: el
    /// perfil ya está guardado y cancelar la señal la perdería.
    /// </summary>
    private async Task SenalarAsync(Guid trabajadorId, Guid perfilId)
    {
        try
        {
            await senalizador.SenalarPerfilTrabajadorCambiadoAsync(trabajadorId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // shortcut: una señal fallida se pierde y el Tenant TCE no se entera hasta el siguiente cambio de ese perfil;
            // mejorarlo con el barrido de reconciliación de señales (B-12b) que reemita las que falten.
            logger.LogWarning(
                "No se pudo emitir la señal Inbound del perfil {PerfilId}; el perfil queda guardado. {Diagnostico}",
                perfilId, DiagnosticoExcepcion.Describir(ex));
        }
    }
}
