using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;

/// <summary>Una fila leída del fichero: su número en el fichero, los datos de identificación, actividad y prevención tal como vienen.</summary>
public sealed record FilaEmpresaContratistaAImportar(int Fila, string? Cif, string? RazonSocial,
    string? Cnae = null, string? OrganizacionSpa = null);

/// <summary>Qué pasó con una fila: se creó la Empresa contratista, se reutilizó la que ya había o se rechazó la fila.</summary>
public enum ResultadoFilaEmpresaContratista
{
    Creada,
    Reutilizada,
    Rechazada,
}

/// <summary>
/// El resultado de una fila. <paramref name="EmpresaId"/> solo viene cuando la fila se aceptó (creada o reutilizada), y entonces
/// es el mismo que devuelve el alta mínima; <paramref name="Motivo"/>, solo cuando se rechazó.
/// </summary>
public sealed record FilaImportadaEmpresaContratista(
    int Fila, string Cif, ResultadoFilaEmpresaContratista Resultado, Guid? EmpresaId, string? Motivo);

/// <summary>El informe por fila, en el orden del fichero: ninguna fila queda fuera de él.</summary>
public sealed record InformeImportacionEmpresasContratistas(IReadOnlyList<FilaImportadaEmpresaContratista> Filas)
{
    public int Creadas => Filas.Count(f => f.Resultado == ResultadoFilaEmpresaContratista.Creada);
    public int Reutilizadas => Filas.Count(f => f.Resultado == ResultadoFilaEmpresaContratista.Reutilizada);
    public int Rechazadas => Filas.Count(f => f.Resultado == ResultadoFilaEmpresaContratista.Rechazada);
}

/// <summary>
/// Importación masiva de Empresas contratistas de Inbound (IN-34) en el Tenant propietario actual. Cada fila es una alta mínima
/// (<see cref="DarDeAltaEmpresaContratistaCommand"/>) enviada por el pipeline completo de MediatR: la misma validación, la misma
/// capacidad, el mismo alcance de Empresas contratistas (<see cref="AlcanceEmpresasContratistas"/>) y las mismas respuestas ante
/// un CIF repetido que el alta de una en una. Esta importación no escribe nada por su cuenta. Además de la
/// capacidad exige la autoridad de carga masiva (Administrador, Dirección CAE o Coordinador CAE): el Gestor CAE da de alta de una en una.
/// <para>
/// Fila a fila, no todo o nada (decisión derivada de IN-34: el código vecino no fija la transaccionalidad de un alta masiva de
/// Inbound): cada alta guarda su fila, una fila rechazada no deshace las anteriores y el informe dice qué pasó con cada una. Si una
/// excepción inesperada corta el lote a medias, las filas ya guardadas persisten y el informe se pierde. Un fallo del alta que
/// no depende de la fila (contexto obsoleto, capacidad retirada, escritura cerrada del Tenant) también corta el lote: la
/// importación devuelve ese error en vez de un informe con el resto de filas rechazadas por lo mismo, y las filas ya guardadas
/// persisten. Si se cancela (o se cierra el circuito), no se envía ninguna fila más. Un
/// segundo envío del mismo fichero no duplica nada: las filas ya creadas vuelven como reutilizadas.
/// </para>
/// <para>
/// Un CIF que se repite dentro del fichero se resuelve una vez: la primera fila aceptada con ese CIF manda y las siguientes se
/// rechazan con el número de esa fila, sin volver a enviar el alta. Un CIF que ya es de una Empresa que el Gestor CAE no puede
/// elegir, o uno de otro Tenant, se trata como en el alta mínima: no se devuelve su Id ni su razón social ni si está de baja.
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ImportarEmpresasContratistasCommand(IReadOnlyList<FilaEmpresaContratistaAImportar> Filas)
    : ICommand<InformeImportacionEmpresasContratistas>, IComandoInbound
{
    /// <summary>
    /// Tope de filas por importación (decisión derivada de IN-34). Cada fila es un alta con sus consultas y su guardado dentro
    /// de la misma petición, así que el tope es mucho menor que el de filas por hoja del análisis de un .xlsx (50.000).
    /// </summary>
    public const int MaximoFilas = 1_000;
}

public class ImportarEmpresasContratistasCommandValidator : AbstractValidator<ImportarEmpresasContratistasCommand>
{
    public ImportarEmpresasContratistasCommandValidator()
    {
        RuleFor(c => c.Filas)
            .Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("El fichero no tiene ninguna Empresa contratista que importar.")
            .Must(f => f.Count <= ImportarEmpresasContratistasCommand.MaximoFilas)
            .WithMessage($"El fichero supera el máximo de {ImportarEmpresasContratistasCommand.MaximoFilas} filas por importación.");

        RuleForEach(c => c.Filas).NotNull().WithMessage("El fichero trae una fila vacía.");
    }
}

public class ImportarEmpresasContratistasCommandHandler(
    IAutorizacionInbound autorizacionInbound, ISender sender, PuertaAccesoDatos puerta, IAutorizacionEscrituraEfectiva autorizacionEscrituraEfectiva,
    ICurrentUserService usuario, IDirectorioUsuariosService directorio, IInvalidadorAlcance? invalidador = null)
    : IRequestHandler<ImportarEmpresasContratistasCommand, Result<InformeImportacionEmpresasContratistas>>
{
    // Sin estado: se valida la fila aquí antes de enviarla, para que un dato mal escrito, que en un fichero real es lo normal, no
    // llegue al pipeline como excepción (LoggingBehavior la registraría como error con su traza). El pipeline sigue validando el
    // alta al enviarla.
    private static readonly DarDeAltaEmpresaContratistaCommandValidator ValidadorAlta = new();

    /// <summary>
    /// Los rechazos del alta mínima que dependen de la fila: su CIF o su razón social. Cualquier otro fallo del alta (la pestaña
    /// con un contexto obsoleto, la capacidad retirada a mitad de lote, la escritura cerrada del Tenant, un conflicto) no es de la
    /// fila y valdría igual para todas las que faltan: corta el lote y es el resultado de la importación. Lista cerrada a
    /// propósito: un código nuevo del alta corta el lote hasta que alguien decida que es de la fila.
    /// </summary>
    internal static readonly HashSet<string> RechazosDeFila =
    [
        DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: false).Codigo,
        DuplicadosEmpresa.ErrorDuplicado(dadaDeBaja: true).Codigo,
        DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false).Codigo,
        DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: true).Codigo,
        DarDeAltaEmpresaContratistaCommandHandler.CodigoEsEmpresaPropia,
    ];

    public static readonly Error SinAutoridadCargaMasiva = Error.Crear(
        "ImportacionEmpresasContratistas.SinAutoridadCargaMasiva",
        "Solo el Administrador, la Dirección CAE o el Coordinador CAE pueden importar Empresas contratistas en bloque.");

    public async Task<Result<InformeImportacionEmpresasContratistas>> Handle(
        ImportarEmpresasContratistasCommand request, CancellationToken cancellationToken)
    {
        // El endpoint la exige antes de leer el XLSX. El comando la vuelve a exigir antes de procesar las filas.
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<InformeImportacionEmpresasContratistas>(AutorizacionInboundErrores.SinCapacidad);

        // Una importación es una carga masiva: la hacen el Administrador, la Dirección CAE y el Coordinador CAE; el Gestor CAE
        // conserva el alta de una en una (misma regla que el Importador, IAutorizacionEscrituraEfectiva). El alcance de cada fila lo
        // sigue decidiendo el alta mínima.
        var autoridad = await autorizacionEscrituraEfectiva.ObtenerAutoridadCargaMasivaAsync(cancellationToken);
        if (autoridad == AutoridadCargaMasiva.Ninguna)
            return Result.Fallo<InformeImportacionEmpresasContratistas>(SinAutoridadCargaMasiva);

        // Un lote largo retiene la puerta de acceso a datos del circuito (reentrante para sus altas): si el circuito se cierra, se
        // le pide que termine, y entre filas no se envía ninguna más.
        using var cancelacion = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, puerta.AlCerrarse);
        var token = cancelacion.Token;

        var informe = new List<FilaImportadaEmpresaContratista>(request.Filas.Count);
        var aceptadasPorCif = new Dictionary<string, int>(StringComparer.Ordinal);

        // Las altas por fila no cuentan en la ventana de salud: un rechazo de negocio por fila no es un fallo del sistema, y esta
        // importación cuenta una vez al terminar (AmbitoLoteDeSalud).
        using var lote = AmbitoLoteDeSalud.Abrir();
        foreach (var fila in request.Filas)
        {
            // Entre filas: si quien importa cancela o se cierra el circuito, no se envían más altas. Las filas ya guardadas
            // persisten (ver la nota de clase); el informe de las que no llegaron a enviarse no existe.
            token.ThrowIfCancellationRequested();
            invalidador?.Invalidar();
            if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, token))
                return Result.Fallo<InformeImportacionEmpresasContratistas>(AutorizacionInboundErrores.SinCapacidad);
            // La sesión conserva su perfil de origen durante el lote. La cuenta solo confirma que sigue
            // vigente, nunca sustituye al rol efectivo ni concede por sí misma la carga masiva.
            if (await autorizacionEscrituraEfectiva.ObtenerAutoridadCargaMasivaAsync(token) != autoridad
                || await usuario.ObtenerUsuarioActualIdAsync() is not { } usuarioId
                || await usuario.ObtenerTenantOrigenIdAsync() is not { } origen
                || await usuario.ObtenerPerfilQueDecideAlcanceAsync() is not { } perfil
                || !await directorio.EsCuentaActivaConRolAsync(usuarioId, origen, perfil, token))
                return Result.Fallo<InformeImportacionEmpresasContratistas>(SinAutoridadCargaMasiva);
            var cif = (fila.Cif ?? string.Empty).Trim();
            // Se admite escrito con guiones o puntos, o un DNI sin su cero inicial, como en el alta de una en una. El informe
            // conserva lo que dice el fichero.
            var clave = ValidadorIdentificacion.Normalizar(cif) ?? string.Empty;
            if (clave.Length > 0 && aceptadasPorCif.TryGetValue(clave, out var primera))
            {
                informe.Add(Rechazada(fila, cif, $"Esta identificación fiscal ya está en la fila {primera} de este fichero."));
                continue;
            }

            var (resultado, corte) = await AltaAsync(fila, cif, clave, token);
            if (corte is not null)
                return Result.Fallo<InformeImportacionEmpresasContratistas>(corte);
            informe.Add(resultado!);
            if (resultado!.Resultado != ResultadoFilaEmpresaContratista.Rechazada)
                aceptadasPorCif[clave] = fila.Fila;
        }

        return Result.Exito(new InformeImportacionEmpresasContratistas(informe));
    }

    /// <summary>La fila del informe o, si el alta falló por algo que no es de la fila, el error que corta el lote.</summary>
    private async Task<(FilaImportadaEmpresaContratista? Fila, Error? Corte)> AltaAsync(
        FilaEmpresaContratistaAImportar fila, string cif, string normalizado, CancellationToken cancellationToken)
    {
        var comando = new DarDeAltaEmpresaContratistaCommand(normalizado, fila.RazonSocial ?? string.Empty, fila.Cnae, fila.OrganizacionSpa);
        var validacion = await ValidadorAlta.ValidateAsync(comando, cancellationToken);
        if (!validacion.IsValid)
            return (Rechazada(fila, cif, string.Join(" ", validacion.Errors.Select(e => e.ErrorMessage).Distinct())), null);

        Result<EmpresaContratistaDadaDeAlta> alta;
        try
        {
            alta = await sender.Send(comando, cancellationToken);
        }
        catch (ValidationException invalida)
        {
            // Defensa: la validación del alta (ValidationBehavior) corre antes de su handler, así que la fila no ha escrito nada.
            return (Rechazada(fila, cif, string.Join(" ", invalida.Errors.Select(e => e.ErrorMessage).Distinct())), null);
        }

        if (alta.EsFallido)
            return RechazosDeFila.Contains(alta.Error.Codigo) ? (Rechazada(fila, cif, alta.Error.Mensaje), null) : (null, alta.Error);

        return (new FilaImportadaEmpresaContratista(
            fila.Fila, cif,
            alta.Valor.Reutilizada ? ResultadoFilaEmpresaContratista.Reutilizada : ResultadoFilaEmpresaContratista.Creada,
            alta.Valor.Id, Motivo: null), null);
    }

    private static FilaImportadaEmpresaContratista Rechazada(FilaEmpresaContratistaAImportar fila, string cif, string motivo) =>
        new(fila.Fila, cif, ResultadoFilaEmpresaContratista.Rechazada, EmpresaId: null, motivo);
}
