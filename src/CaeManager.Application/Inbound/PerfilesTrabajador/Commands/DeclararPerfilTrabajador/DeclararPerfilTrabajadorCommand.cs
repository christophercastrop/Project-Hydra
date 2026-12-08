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
/// <c>Version</c> que se compara es la de la última versión, la que ve quien edita. Dos declaraciones del mismo Trabajador se
/// serializan con un cerrojo por Tenant propietario y Trabajador, que relee la última versión y toma el día de la base; un
/// rechazo de los disparadores (versión ya empezada o Trabajador anonimizado) se responde como conflicto o como no encontrado.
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
    ITransaccionDeComando transaccion,
    ISenalizadorInbound senalizador,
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

        var perfilId = Guid.Empty;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var guardado = await DeclararBajoCerrojoAsync(request, ct);
            if (guardado.EsFallido)
                return Result.Fallo(guardado.Error);
            perfilId = guardado.Valor;
            return Result.Exito();
        }, cancellationToken);
        if (resultado.EsFallido)
            return Result.Fallo<Guid>(resultado.Error);

        // shortcut: con P-6 la señal sale el día en que se guarda y el cambio vale desde mañana, así que quien la procese hoy
        // relee la versión de hoy, y el día en que empieza la versión nueva no sale ninguna; mejorarlo en la PR 2b-2 de IN-43b,
        // con el primer consumidor, con una señal (o un barrido diario) el día en que empieza cada versión.
        await SenalarAsync(request.TrabajadorId, perfilId);
        return Result.Exito(perfilId);
    }

    /// <summary>
    /// Con el cerrojo por Tenant propietario y Trabajador (<see cref="IPerfilTrabajadorRepository.BloquearYObtenerHoyAsync"/>),
    /// dos declaraciones del mismo Trabajador se ejecutan una tras otra: la segunda relee la última versión que confirmó la
    /// primera y, si trae la <c>Version</c> que leyó, ya no coincide y es conflicto. Con <c>Version</c> vacía (el formulario de
    /// un Trabajador sin perfil) no hay token que comparar: la segunda se aplica sobre la primera como un cambio desde mañana,
    /// igual que dos envíos seguidos; que eso sea conflicto es una decisión del contrato de concurrencia de la pantalla. El día
    /// es el de la base tomado con el cerrojo, el reloj del disparador de D-1, así que las dos no pueden decidir con días
    /// distintos sobre el mismo estado.
    /// </summary>
    private async Task<Result<Guid>> DeclararBajoCerrojoAsync(DeclararPerfilTrabajadorCommand request, CancellationToken cancellationToken)
    {
        var hoy = await repositorio.BloquearYObtenerHoyAsync(request.TrabajadorId, cancellationToken);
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
            // Otra declaración dio de alta a la vez la misma versión sin pasar por el cerrojo (la ranura anterior del relevo).
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        }
        catch (PerfilTrabajadorRechazadoPorLaBaseException ex) when (ex.Motivo == MotivoRechazoPerfilTrabajador.VersionEmpezada)
        {
            // La versión de mañana que se sustituía ya ha empezado para la base (medianoche entre el cerrojo y el guardado), y
            // el disparador de D-1 la protege: lo que se editaba ya no es lo que hay, se vuelve a abrir.
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        }
        catch (PerfilTrabajadorRechazadoPorLaBaseException ex) when (ex.Motivo == MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado)
        {
            // La anonimización confirmó entre la comprobación inicial y el guardado, en el alta o en la sustitución: el
            // Trabajador ya no existe para el perfil, como si la comprobación lo hubiera visto.
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        }

        return Result.Exito(guardada.Id);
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
