using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Registrar;

// Registrar entrada y salida en la portería (AF-06b del plan de control de acceso físico). Escriben en la bitácora
// RegistrosAcceso, de solo inserción (AF-06a). Los usa la pantalla de portería del Centro (AF-07,
// /inbound/porteria/{CentroId}). Sin purga (D-11 abierta).
//
// Autorización, en dos capas. AutorizacionEscrituraBehavior deja pasar estos dos comandos, marcados IComandoDeControlAcceso
// (decisión del 2026-11-23, opción B), a los roles con escritura y al rol ControlAcceso, y a ningún otro. Después, el handler
// aplica la de ComprobarCredencialQuery, por el mismo ComprobadorCredencialEnCentro: ControlarAcceso y, para el rol
// ControlAcceso, solo en un Centro que el Gestor CAE le asignó; para un rol con escritura, el Centro en su alcance. El marcador
// abre el rol, no el Centro: fuera del Centro asignado, la denegación es la de sin capacidad y no se escribe nada.

/// <summary>Lo que piden los dos comandos de registro.</summary>
/// <param name="Token">El QR leído; no se guarda.</param>
/// <param name="ClaveIdempotencia">La pone la portería, una por comprobación de la credencial y tipo de registro; un reintento
/// repite la misma, y repetirla devuelve lo ya registrado.</param>
/// <param name="FechaDatosInstantaneaUtc">Solo con <see cref="MedioRegistroAcceso.SinConexion"/>, y obligatoria con él.</param>
public interface ISolicitudRegistroAcceso
{
    string? Token { get; }
    Guid CentroId { get; }
    Guid ClaveIdempotencia { get; }
    MedioRegistroAcceso Medio { get; }
    DateTime? FechaDatosInstantaneaUtc { get; }
}

/// <summary>
/// Reevalúa la credencial en el servidor con el cálculo de <see cref="ComprobarCredencialQuery"/> y rechaza la entrada si no es
/// Autorizado ni Autorizado en tolerancia («puede entrar», Q-10). Guarda ese veredicto en la fila.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record RegistrarEntradaCommand(
    string? Token, Guid CentroId, Guid ClaveIdempotencia, MedioRegistroAcceso Medio = MedioRegistroAcceso.PorteriaWeb,
    DateTime? FechaDatosInstantaneaUtc = null)
    : ICommand<RegistroAccesoDto>, IComandoInbound, IComandoDeControlAcceso, ISolicitudRegistroAcceso;

/// <summary>
/// Se admite aunque el Trabajador ya no esté autorizado (D-4), con el veredicto del momento, pero no sin una entrada abierta
/// suya en el Centro (<see cref="RegistroAcceso.RegistrarSalida"/>). Quien tiene una entrada abierta siempre puede salir (DI-4 y
/// la decisión del 2026-11-25): también con la credencial revocada o en estado Caducada, con el token de una serie antigua o
/// con el token caducado, si la firma verifica, el token cubre este Centro y la entrada abierta es de esa misma credencial en
/// este Centro; entonces el veredicto es No autorizado. Sin esa entrada, la respuesta es la de una credencial que no vale. La
/// firma alterada, el <c>kid</c> desconocido y la credencial de otro Tenant TCE nunca se admiten, y la entrada con una
/// credencial que no vale se sigue rechazando.
/// </summary>
/// <param name="EntradaId">La entrada que se comprobó (<see cref="ComprobacionCredencialDto.EntradaAbiertaId"/>). La salida cierra esa
/// y ninguna otra: si otro puesto ya registró la salida y una entrada nueva, no se escribe nada, como en
/// <see cref="RegistrarSalidaManualCommand"/>. Repetir la clave devuelve su salida solo si cerró esta misma entrada.</param>
[AreaDelEncargo("ContratosAcceso")]
public record RegistrarSalidaCommand(
    string? Token, Guid CentroId, Guid ClaveIdempotencia, Guid EntradaId, MedioRegistroAcceso Medio = MedioRegistroAcceso.PorteriaWeb,
    DateTime? FechaDatosInstantaneaUtc = null)
    : ICommand<RegistroAccesoDto>, IComandoInbound, IComandoDeControlAcceso, ISolicitudRegistroAcceso;

/// <param name="YaRegistrado">La clave ya había registrado este evento: no se escribió otra fila.</param>
public record RegistroAccesoDto(
    Guid RegistroId, TipoRegistroAcceso Tipo, VeredictoRegistroAcceso Veredicto, DateTime OcurridoEnUtc, bool YaRegistrado)
{
    public bool HoraCorregida { get; init; }
}

public static class RegistroAccesoErrores
{
    /// <summary>Igual para todos los casos de <see cref="ResultadoComprobacionCredencial.CredencialNoValida"/>.</summary>
    public static readonly Error CredencialNoValida = Error.Crear("RegistroAcceso.CredencialNoValida", "La credencial no es válida.");

    public static readonly Error EntradaNoAutorizada = Error.Crear(
        "RegistroAcceso.EntradaNoAutorizada", "El Trabajador no está autorizado a entrar en este Centro: no se ha registrado la entrada.");

    public static readonly Error SinEntradaAbierta = Error.Crear(
        "RegistroAcceso.SinEntradaAbierta", "Este Trabajador no tiene una entrada abierta en este Centro: no se ha registrado la salida.");

    /// <summary>La entrada abierta no es la que se comprobó: otro puesto registró movimientos entre medias.</summary>
    public static readonly Error EntradaDistinta = Error.Crear(
        "RegistroAcceso.EntradaDistinta", "La entrada abierta ya no es la que se comprobó: no se ha registrado la salida. Vuelve a leer la credencial.");

    /// <summary>La clave ya registró otro evento (otro tipo, otro Centro u otra persona): no se dice cuál.</summary>
    public static readonly Error ClaveYaUsada = Error.Crear(
        "RegistroAcceso.ClaveYaUsada", "Este intento de registro ya se usó para otro evento. Vuelve a leer la credencial.");
}

/// <summary>
/// La regla de coherencia del módulo: un lector de tercero exige su punto de acceso, que esta vía (la de una persona en la
/// portería) no lleva, así que no lo admite; la fecha de los datos de la instantánea va solo con «sin conexión» y es obligatoria
/// con él. La repite <see cref="RegistroAcceso"/>.
/// </summary>
public abstract class SolicitudRegistroAccesoValidator<T> : AbstractValidator<T> where T : ISolicitudRegistroAcceso
{
    protected SolicitudRegistroAccesoValidator()
    {
        RuleFor(c => c.Token).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.ClaveIdempotencia).NotEmpty();
        RuleFor(c => c.Medio).IsInEnum();
        RuleFor(c => c.Medio).NotEqual(MedioRegistroAcceso.LectorTercero)
            .WithMessage("Un lector de tercero registra con su punto de acceso; esta vía es la de una persona en la portería.");
        RuleFor(c => c.FechaDatosInstantaneaUtc).NotNull().When(c => c.Medio == MedioRegistroAcceso.SinConexion)
            .WithMessage("Un registro sin conexión necesita la fecha de los datos de su instantánea.");
        RuleFor(c => c.FechaDatosInstantaneaUtc).Null().When(c => c.Medio != MedioRegistroAcceso.SinConexion)
            .WithMessage("Solo un registro sin conexión lleva la fecha de los datos de una instantánea.");
        RuleFor(c => c.FechaDatosInstantaneaUtc).Must(f => f!.Value.Kind == DateTimeKind.Utc)
            .When(c => c.FechaDatosInstantaneaUtc is not null)
            .WithMessage("La fecha de los datos de la instantánea va en UTC.");
    }
}

public class RegistrarEntradaCommandValidator : SolicitudRegistroAccesoValidator<RegistrarEntradaCommand>
{
}

public class RegistrarSalidaCommandValidator : SolicitudRegistroAccesoValidator<RegistrarSalidaCommand>
{
    public RegistrarSalidaCommandValidator()
    {
        RuleFor(c => c.EntradaId).NotEmpty();
        // La bitácora rotula «Salida sin carné» por este medio: solo la escribe RegistrarSalidaManualCommand.
        RuleFor(c => c.Medio).NotEqual(MedioRegistroAcceso.Manual)
            .WithMessage("Una salida manual se registra como salida sin carné, no con un carné.");
    }
}

public class RegistrarEntradaCommandHandler(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound,
    IRegistroAccesoRepository registros,
    ITransaccionDeComando transaccion,
    TimeProvider reloj)
    : IRequestHandler<RegistrarEntradaCommand, Result<RegistroAccesoDto>>
{
    public Task<Result<RegistroAccesoDto>> Handle(RegistrarEntradaCommand request, CancellationToken cancellationToken) =>
        new RegistradorAcceso(
                new ComprobadorCredencialEnCentro(firmante, credenciales, centrosAsignados, contratosContext, evidenciasContext,
                    plantillasContext, tiposContext, alcanceDatos, currentUser, autorizacionInbound),
                registros, transaccion, currentUser, reloj)
            .RegistrarAsync(request, TipoRegistroAcceso.Entrada, cancellationToken);
}

public class RegistrarSalidaCommandHandler(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound,
    IRegistroAccesoRepository registros,
    ITransaccionDeComando transaccion,
    TimeProvider reloj)
    : IRequestHandler<RegistrarSalidaCommand, Result<RegistroAccesoDto>>
{
    public Task<Result<RegistroAccesoDto>> Handle(RegistrarSalidaCommand request, CancellationToken cancellationToken) =>
        new RegistradorAcceso(
                new ComprobadorCredencialEnCentro(firmante, credenciales, centrosAsignados, contratosContext, evidenciasContext,
                    plantillasContext, tiposContext, alcanceDatos, currentUser, autorizacionInbound),
                registros, transaccion, currentUser, reloj)
            .RegistrarAsync(request, TipoRegistroAcceso.Salida, cancellationToken);
}

/// <summary>
/// Tras autorizar y resolver los reintentos, la credencial identifica al Trabajador cuyo registro se serializa.
/// Dentro de la transacción se vuelven a decidir la autorización, la clave y la aptitud. Dos salidas no pueden
/// cerrar la misma entrada. Mientras siga abierta, se rechaza una segunda entrada (B037).
/// </summary>
internal sealed class RegistradorAcceso(
    ComprobadorCredencialEnCentro comprobador, IRegistroAccesoRepository registros, ITransaccionDeComando transaccion,
    ICurrentUserService currentUser, TimeProvider reloj)
{
    internal async Task<Result<RegistroAccesoDto>> RegistrarAsync(
        ISolicitudRegistroAcceso solicitud, TipoRegistroAcceso tipo, CancellationToken cancellationToken)
    {
        if (await comprobador.PuedeOperarAsync(solicitud.CentroId, cancellationToken,
                registrarSalida: tipo == TipoRegistroAcceso.Salida) is null
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);

        if (await registros.ObtenerPorClaveAsync(solicitud.ClaveIdempotencia, cancellationToken) is { } yaRegistrado)
            return await RepetidoAsync(yaRegistrado, solicitud, tipo, usuarioId, cancellationToken);

        if (await comprobador.CredencialDelTenantAsync(solicitud.Token, cancellationToken) is not { } delToken)
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.CredencialNoValida);

        Result<RegistroAccesoDto>? resultado = null;
        try
        {
            // La transacción deshace todo lo que no termine en éxito; con reintentos, cada intento vuelve a leerlo todo dentro.
            await transaccion.EjecutarAsync(async ct =>
            {
                resultado = await RegistrarBajoCerrojoAsync(solicitud, tipo, usuarioId, delToken, ct);
                return resultado ?? Result.Fallo(RegistroAccesoErrores.ClaveYaUsada);
            }, cancellationToken);
        }
        catch (EntradaEnCentroDeBajaException) when (tipo == TipoRegistroAcceso.Entrada)
        {
            return Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);
        }
        catch (RegistroSinParticipacionException) when (tipo == TipoRegistroAcceso.Entrada)
        {
            // Defensa en profundidad (IN-44, parte 2c2): la base no admite la participación citada. Hoy no tiene camino, porque
            // la participación vigente ya empezó y una empezada no se anula; si lo tuviera, la base no deja fila y la entrada
            // no está autorizada, que es lo que diría la comprobación siguiente. En una salida solo lo tendría una entrada
            // amparada por una participación sin empezar que se anulara después (residual 2 de la migración de la parte 2b2:
            // solo una fila sin participación escrita, de la ranura anterior); no se disfraza de otro error: se propaga.
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada);
        }

        if (resultado is not null)
            return resultado;

        // Otro registro con la misma clave, de otro Trabajador o de otro Centro (otro cerrojo), se escribió antes (23505). La
        // transacción que lo intentó ya se deshizo: su fila se lee fuera de ella.
        var ganador = await registros.ObtenerPorClaveAsync(solicitud.ClaveIdempotencia, cancellationToken)
            ?? throw new InvalidOperationException("El índice único rechazó la clave, pero su fila no se encuentra en el Tenant.");
        return await RepetidoAsync(ganador, solicitud, tipo, usuarioId, cancellationToken);
    }

    /// <summary><c>null</c> si el índice único rechazó la clave: quien llama lee la fila ganadora fuera de la transacción.</summary>
    private async Task<Result<RegistroAccesoDto>?> RegistrarBajoCerrojoAsync(
        ISolicitudRegistroAcceso solicitud, TipoRegistroAcceso tipo, Guid usuarioId, CredencialAcceso delToken,
        CancellationToken cancellationToken)
    {
        await registros.BloquearDelTrabajadorEnCentroAsync(
            delToken.TenantId, solicitud.CentroId, delToken.TenantOrigenId, delToken.TrabajadorOrigenId, cancellationToken);

        // Primero el Trabajador. Mientras se espera puede ganar la retirada de la asignación. Después se comparte
        // el candado de AsignarCentrosControlAcceso hasta confirmar.
        await comprobador.BloquearAsignacionesAsync(delToken.TenantId, usuarioId, cancellationToken);

        // La baja espera a la vigencia y la regeneración bloquea el Centro antes de actualizar la credencial.
        // Tomar la vigencia antes que la credencial evita el ciclo entre las tres operaciones, y antes de autorizar
        // hace que una baja confirmada durante la espera responda como tal. La salida admite el Centro de baja.
        if (tipo == TipoRegistroAcceso.Entrada)
            await registros.BloquearVigenciaDelCentroAsync(solicitud.CentroId, cancellationToken);

        // La primera autorización solo permite llegar al cerrojo. La proyección y la identidad válidas son las
        // de esta segunda lectura. TransaccionDeComando invalida la cartera al comenzar cada intento propio.
        if (await comprobador.PuedeOperarAsync(solicitud.CentroId, cancellationToken,
                registrarSalida: tipo == TipoRegistroAcceso.Salida) is not { } completa
            || await currentUser.ObtenerUsuarioActualIdAsync() != usuarioId)
            return Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);

        // Un reintento con la misma clave que esperaba al cerrojo encuentra ya la fila del primero.
        if (await registros.ObtenerPorClaveAsync(solicitud.ClaveIdempotencia, cancellationToken) is { } yaRegistrado)
            return await RepetidoAsync(yaRegistrado, solicitud, tipo, usuarioId, cancellationToken);

        if (!await registros.BloquearCredencialAsync(delToken.TenantId, delToken.Id, cancellationToken))
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.CredencialNoValida);

        // Ambos movimientos se ordenan bajo el mismo cerrojo. La vigencia siempre usa la hora real del servidor.
        var ultimo = await registros.UltimoDelTrabajadorEnCentroAsync(
            solicitud.CentroId, delToken.TenantOrigenId, delToken.TrabajadorOrigenId, cancellationToken);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(ahora);

        // Solo la salida admite la credencial que no vale para entrar, y solo sobre la entrada abierta de esa credencial (abajo).
        var comprobacion = tipo == TipoRegistroAcceso.Salida
            ? comprobador.ComprobarParaSalidaAsync(solicitud.Token, solicitud.CentroId, completa, hoy, cancellationToken)
            : comprobador.ComprobarParaEntradaAsync(solicitud.Token, solicitud.CentroId, completa, hoy, cancellationToken);
        // El mismo token da la misma credencial; si su sujeto no fuera el serializado, falla cerrado.
        if (await comprobacion is not { } comprobada
            || comprobada.Credencial.TenantId != delToken.TenantId
            || comprobada.Credencial.Id != delToken.Id
            || comprobada.Credencial.TenantOrigenId != delToken.TenantOrigenId
            || comprobada.Credencial.TrabajadorOrigenId != delToken.TrabajadorOrigenId)
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.CredencialNoValida);

        var credencial = comprobada.Credencial;
        var sujeto = new RegistroAcceso.Sujeto(credencial.Id, credencial.TenantOrigenId, credencial.TrabajadorOrigenId, credencial.SujetoNombre);
        var veredicto = Veredicto(comprobada.Resultado);

        RegistroAcceso.LugarRegistroAcceso? lugarEntrada = null;
        if (tipo == TipoRegistroAcceso.Entrada)
        {
            // Sin participación vigente no hay aptitud (parte 2c1); que falte aquí con aptitud es imposible y falla cerrado.
            if (veredicto == VeredictoRegistroAcceso.NoAutorizado || comprobada.Aptitud is not { } aptitud
                || comprobada.ParticipacionContratoAccesoId is not { } participacionId)
                return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada);

            // La clave ya se comprobó bajo el cerrojo del Trabajador en el Centro. No se distingue
            // si otra credencial abrió la estancia ni se revela a qué contrato corresponde.
            if (RegistroAcceso.EsEntradaAbierta(ultimo))
                return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada);

            // El contrato de acceso y la participación que dan el estado: los que amparan la entrada (IN-44, parte 2c2).
            lugarEntrada = new RegistroAcceso.LugarRegistroAcceso(
                solicitud.CentroId, aptitud.Dto.ContratoAccesoId, aptitud.Dto.EmpresaContratistaId, participacionId);
        }
        else
        {
            // Con una credencial que no vale para entrar, sin la entrada abierta de esta misma credencial en este Centro, la
            // respuesta es la de cualquier credencial que no vale: «sin entrada abierta» diría que es una credencial vigente.
            if (!await comprobada.PuedeCerrarEntradaAsync(registros, ultimo, bloquear: true, cancellationToken))
                return Result.Fallo<RegistroAccesoDto>(
                    comprobada.SoloSalida || comprobada.RequiereReemision || RegistroAcceso.EsEntradaAbierta(ultimo)
                        ? RegistroAccesoErrores.CredencialNoValida
                        : RegistroAccesoErrores.SinEntradaAbierta);

            // Solo la entrada que se comprobó. Va después: a una credencial que no vale no se le dice que hay otra entrada.
            if (solicitud is not RegistrarSalidaCommand salida || ultimo!.Id != salida.EntradaId)
                return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaDistinta);
        }

        if (tipo == TipoRegistroAcceso.Entrada && DiaDeNegocio.Hoy(reloj) != hoy)
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.CredencialNoValida);
        var registro = RegistroAcceso.RegistrarEnPorteria(ultimo, tipo, solicitud.Medio, lugarEntrada, sujeto,
            veredicto, ahora, usuarioId, solicitud.ClaveIdempotencia, solicitud.FechaDatosInstantaneaUtc);
        registros.Agregar(registro);
        // false: el índice único rechazó la clave (23505). La fila ganadora se lee fuera, después de deshacer esta transacción.
        if (!await registros.GuardarAsync(cancellationToken))
            return null;
        // Guardar puede esperar a otra sesión. Una entrada con el día anterior exige repetir la comprobación.
        return tipo == TipoRegistroAcceso.Entrada && DiaDeNegocio.Hoy(reloj) != hoy
            ? Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.CredencialNoValida)
            : Result.Exito(Dto(registro, yaRegistrado: false));
    }

    /// <summary>
    /// Lo ya registrado con la clave, solo si es el mismo evento: mismo tipo, mismo Centro, la misma persona que registra y la
    /// misma credencial (la firma del token, sin volver a evaluarla: un reintento vale aunque el token haya caducado entre medias).
    /// Sin la credencial, la clave de A reutilizada con el token de B confirmaría la entrada de B sin evaluarla y sin fila. En una
    /// salida, además, la misma entrada cerrada: la fila no la guarda y se lee de la bitácora, donde es el movimiento anterior
    /// del Trabajador en el Centro, que ya no cambia aunque después haya entrado otra vez. Si no es el mismo evento, un error que no dice nada de la otra fila: la comprobación solo da la hora y la referencia de la
    /// entrada abierta que la credencial puede cerrar (decisión del 2026-12-24).
    /// </summary>
    private async Task<Result<RegistroAccesoDto>> RepetidoAsync(
        RegistroAcceso registro, ISolicitudRegistroAcceso solicitud, TipoRegistroAcceso tipo, Guid usuarioId,
        CancellationToken cancellationToken) =>
        registro.Tipo == tipo && registro.CentroId == solicitud.CentroId && registro.RegistradoPorUsuarioId == usuarioId
        && comprobador.CredencialDelToken(solicitud.Token) == registro.CredencialId
        && (solicitud is not RegistrarSalidaCommand salida
            || (await registros.AnteriorDelTrabajadorEnCentroAsync(registro, cancellationToken))?.Id == salida.EntradaId)
            ? Result.Exito(Dto(registro, yaRegistrado: true))
            : Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.ClaveYaUsada);

    internal static RegistroAccesoDto Dto(RegistroAcceso registro, bool yaRegistrado) =>
        new(registro.Id, registro.Tipo, registro.VeredictoAlRegistrar, registro.OcurridoEnUtc, yaRegistrado)
        {
            HoraCorregida = registro.HoraCorregida
        };

    private static VeredictoRegistroAcceso Veredicto(ResultadoComprobacionCredencial resultado) => resultado switch
    {
        ResultadoComprobacionCredencial.Autorizado => VeredictoRegistroAcceso.Autorizado,
        ResultadoComprobacionCredencial.AutorizadoEnTolerancia => VeredictoRegistroAcceso.AutorizadoEnTolerancia,
        _ => VeredictoRegistroAcceso.NoAutorizado,
    };
}
