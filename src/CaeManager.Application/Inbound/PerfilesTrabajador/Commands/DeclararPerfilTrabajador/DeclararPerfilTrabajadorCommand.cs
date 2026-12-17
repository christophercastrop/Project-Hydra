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
/// serializan con un cerrojo por Tenant propietario y Trabajador. Después se bloquea y revalida al Trabajador y se toma
/// el día de la base. Un rechazo de los disparadores se responde como conflicto o como Trabajador no encontrado.
/// </para>
/// <para>
/// <b>Reintentos.</b> La transacción puede repetirse tras un fallo transitorio, también si el COMMIT llegó y solo se perdió su
/// respuesta. Si encuentra guardada su propia versión, emite la señal una sola vez y responde éxito salvo en el alta
/// con <c>ExigirSinPerfil</c>, que responde conflicto. Solo se vuelve a aplicar la solicitud si la última versión sigue
/// siendo la que vio el primer intento.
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
    IReadOnlyList<string> CodigosRiesgos, string? CodigoConvenio, Guid Version = default, bool ExigirSinPerfil = false) : ICommand<Guid>;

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
        // Solo una edición con versión puede conservar el convenio sin enviarlo al formulario.
        RuleFor(c => c.CodigoConvenio).NotEmpty().When(c => c.Version == Guid.Empty || c.CodigoConvenio is not null);
    }
}

public static class DeclararPerfilTrabajadorErrores
{
    public static readonly Error SoloAdministrador = Error.Crear(
        "PerfilTrabajador.SoloAdministrador", "Solo quien administra la organización puede declarar el perfil del trabajador.");

    public static readonly Error TrabajadorNoEncontrado = Error.Crear(
        "Trabajador.NoEncontrado", "No encontramos este trabajador.");

    public static readonly Error ActividadNoActiva = Error.Crear(
        "PerfilTrabajador.ActividadNoActiva", "Selecciona actividades activas del catálogo de actividades.");

    public static readonly Error RiesgoNoActivo = Error.Crear(
        "PerfilTrabajador.RiesgoNoActivo", "Selecciona riesgos activos del catálogo de riesgos.");

    public static readonly Error Conflicto = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto, "Revisa la última declaración del perfil del trabajador antes de volver a guardar.");

    public static Error Invalido(string mensaje) => Error.Crear("PerfilTrabajador.Invalido", mensaje);
}

/// <summary>Permiso de declaración para la ficha. La visibilidad del Trabajador se comprueba por separado.</summary>
public interface IPermisoDeclararPerfilTrabajador
{
    Task<Result> ComprobarAsync(CancellationToken cancellationToken);
}

public class DeclararPerfilTrabajadorCommandHandler(
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService currentUserService,
    IAlcanceDatosService alcanceDatos,
    IPerfilTrabajadorRepository repositorio,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion,
    ISenalizadorInbound senalizador,
    ITenantActual tenantActual,
    IInvalidadorAlcance invalidador,
    ILogger<DeclararPerfilTrabajadorCommandHandler> logger)
    : IRequestHandler<DeclararPerfilTrabajadorCommand, Result<Guid>>, IPermisoDeclararPerfilTrabajador
{
    public async Task<Result> ComprobarAsync(CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return Result.Fallo(DeclararPerfilTrabajadorErrores.SoloAdministrador);

        return Result.Exito();
    }

    public async Task<Result<Guid>> Handle(DeclararPerfilTrabajadorCommand request, CancellationToken cancellationToken)
    {
        var permiso = await ComprobarAsync(cancellationToken);
        if (permiso.EsFallido)
            return Result.Fallo<Guid>(permiso.Error);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty
            || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        // El rol efectivo Administrador tiene acceso total. Se conserva la consulta de cartera como defensa en profundidad.
        if (!await repositorio.ExisteTrabajadorDelTenantAsync(request.TrabajadorId, cancellationToken)
            || !await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, cancellationToken))
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);

        PerfilTrabajador? perfilGuardado = null;
        var altaYaConfirmada = false;
        var recuperada = false;
        UltimaObservada? observada = null;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            if (tenantActual.TenantId != tenant)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            if (await repositorio.BloquearYObtenerHoyAsync(request.TrabajadorId, ct) is not { } hoy)
                return Result.Fallo(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);

            invalidador.Invalidar();
            if (tenantActual.TenantId != tenant)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

            // Si se perdió la respuesta del COMMIT, la escritura propia ya merece su señal, incluso si el alta
            // de pantalla debe informar del conflicto. No se repite la escritura.
            if (perfilGuardado is not null && await repositorio.CoincideVersionGuardadaAsync(perfilGuardado, ct))
            {
                altaYaConfirmada = request.ExigirSinPerfil;
                recuperada = true;
                return Result.Exito();
            }

            if (await currentUserService.ObtenerUsuarioActualIdAsync() != actor)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            var vigente = await ComprobarAsync(ct);
            if (vigente.EsFallido)
                return vigente;
            if (!await repositorio.ExisteTrabajadorDelTenantAsync(request.TrabajadorId, ct)
                || !await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, ct))
                return Result.Fallo(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);

            // El cerrojo se suelta entre intentos. Si la última versión ya no es la que vio el primero, otra declaración ha
            // confirmado entre medias (quizá encima de la nuestra) y volver a aplicar la solicitud la pisaría: con Version
            // vacía no habría token que lo impidiera. Si no ha cambiado, el intento anterior no confirmó y se aplica de nuevo.
            var ultima = await repositorio.ObtenerUltimaAsync(request.TrabajadorId, ct);
            var actual = UltimaObservada.De(ultima);
            if (observada is { } anterior && anterior != actual)
                return Result.Fallo(DeclararPerfilTrabajadorErrores.Conflicto);
            observada = actual;

            var guardado = await DeclararBajoCerrojoAsync(request, ultima, hoy, ct);
            if (guardado.EsFallido)
                return Result.Fallo(guardado.Error);
            perfilGuardado = guardado.Valor;
            return Result.Exito();
        }, cancellationToken);
        if (resultado.EsFallido)
            return Result.Fallo<Guid>(resultado.Error);

        // shortcut: con P-6 la señal sale el día en que se guarda y el cambio vale desde mañana, así que quien la procese hoy
        // relee la versión de hoy, y el día en que empieza la versión nueva no sale ninguna; mejorarlo en la PR 2b-2 de IN-43b,
        // con el primer consumidor, con una señal (o un barrido diario) el día en que empieza cada versión.
        var perfilId = perfilGuardado!.Id;
        if (tenantActual.TenantId != tenant)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        await SenalarAsync(request.TrabajadorId, perfilId);
        if (tenantActual.TenantId != tenant || await currentUserService.ObtenerUsuarioActualIdAsync() != actor)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        if (recuperada)
        {
            var vigente = await ComprobarAsync(cancellationToken);
            if (vigente.EsFallido)
                return Result.Fallo<Guid>(vigente.Error);
            if (!await repositorio.ExisteTrabajadorDelTenantAsync(request.TrabajadorId, cancellationToken)
                || !await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, cancellationToken))
                return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        }
        return altaYaConfirmada ? Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto) : Result.Exito(perfilId);
    }

    /// <summary>
    /// La última versión que vio el primer intento, o ninguna (los dos valores nulos); «todavía no se ha leído» es que no haya
    /// <see cref="UltimaObservada"/>. Copia los valores porque la entidad cambia al sustituirla en el sitio y al guardarla.
    /// </summary>
    private readonly record struct UltimaObservada(Guid? Id, Guid? Version)
    {
        public static UltimaObservada De(PerfilTrabajador? ultima) => new(ultima?.Id, ultima?.Version);
    }

    /// <summary>
    /// Con el cerrojo por Tenant propietario y Trabajador (<see cref="IPerfilTrabajadorRepository.BloquearYObtenerHoyAsync"/>),
    /// el alta desde pantalla exige que <paramref name="ultima"/> siga siendo nula. Si ya hay declaración, incluso
    /// al reenviar el alta tras perder la respuesta, es conflicto. La edición compara la versión que vio la pantalla.
    /// Sin <c>ExigirSinPerfil</c> ni versión, la solicitud se aplica sobre la última declaración observada en el primer
    /// intento. El disparador de D-1 comprueba el día de la base al guardar.
    /// </summary>
    private async Task<Result<PerfilTrabajador>> DeclararBajoCerrojoAsync(
        DeclararPerfilTrabajadorCommand request, PerfilTrabajador? ultima, DateOnly hoy, CancellationToken cancellationToken)
    {
        if ((request.ExigirSinPerfil && ultima is not null) || (ultima is null && request.Version != Guid.Empty))
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.Conflicto);
        if (ultima is not null && ConcurrenciaOptimista.Verificar(ultima, request.Version, "este perfil del trabajador") is { } conflicto)
            return Result.Fallo<PerfilTrabajador>(conflicto);

        var convenio = request.CodigoConvenio ?? (request.Version != Guid.Empty ? ultima?.CodigoConvenio : null);
        PerfilTrabajador declaracion;
        try
        {
            declaracion = PerfilTrabajador.Declarar(
                request.TrabajadorId, request.CodigoPuesto, request.CodigosActividades, request.CodigosRiesgos, convenio ?? string.Empty, hoy);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.Invalido(ex.Message));
        }

        if (!await repositorio.ActividadesActivasAsync(declaracion.CodigosActividades, cancellationToken))
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.ActividadNoActiva);

        if (!await repositorio.RiesgosActivosAsync(declaracion.CodigosRiesgos, cancellationToken))
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);

        // La versión que se guarda: la primera (desde hoy), una nueva desde mañana o la de mañana sustituida (P-6, D-1).
        PerfilTrabajador guardada;
        if (ultima is not null)
        {
            var nueva = ultima.Cambiar(declaracion.CodigoPuesto, declaracion.CodigosActividades,
                declaracion.CodigosRiesgos, declaracion.CodigoConvenio, hoy);
            if (nueva is not null)
                repositorio.Agregar(nueva);
            guardada = nueva ?? ultima;
        }
        else
        {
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
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.Conflicto);
        }
        catch (PerfilTrabajadorRechazadoPorLaBaseException ex) when (ex.Motivo == MotivoRechazoPerfilTrabajador.VersionEmpezada)
        {
            // La medianoche entre el cerrojo y el guardado puede hacer que la sucesora que se quería insertar o sustituir
            // ya haya empezado para la base.
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.Conflicto);
        }
        catch (PerfilTrabajadorRechazadoPorLaBaseException ex) when (ex.Motivo == MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado)
        {
            return Result.Fallo<PerfilTrabajador>(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        }

        return Result.Exito(guardada);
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
