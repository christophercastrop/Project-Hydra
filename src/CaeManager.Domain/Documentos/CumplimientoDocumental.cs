namespace CaeManager.Domain.Documentos;

/// <summary>
/// De quién se mide un porcentaje de cumplimiento documental. Decisión del propietario, 2026-10-03:
/// cada porcentaje mide SU contexto y no existe una cifra de «archivo entero» del Tenant.
/// <list type="bullet">
/// <item><see cref="Centro"/> — la documentación exigida por el Centro a los Trabajadores con Asignación activa en él.</item>
/// <item><see cref="Trabajador"/> — la documentación exigida al Trabajador en todos los Centros donde tiene Asignación activa.</item>
/// <item><see cref="Empresa"/> — la documentación de los Trabajadores de esa Empresa (la que le exigen los Centros donde trabajan).
/// Los documentos de ámbito Empresa no entran todavía: ver «Fuera del universo» en <see cref="CumplimientoDocumental"/>.</item>
/// <item><see cref="ClienteEmpresarial"/> — toda la documentación exigida en los Centros de ese Cliente empresarial.</item>
/// </list>
/// </summary>
public enum ContextoCumplimiento
{
    Centro = 0,
    Trabajador = 1,
    Empresa = 2,
    ClienteEmpresarial = 3
}

/// <summary>
/// Un par Trabajador × TipoDocumento que un Centro exige hoy, con el estado del documento que lo representa
/// (<see cref="EstadoDocumento.Faltante"/> si no hay ninguno). Es la unidad con la que se mide cualquier contexto de
/// <see cref="ContextoCumplimiento"/>: el mismo par cuenta una vez por Centro que lo exige.
/// </summary>
/// <param name="CentroId">Centro que exige el tipo.</param>
/// <param name="ClienteEmpresarialId"><c>Centro.ClienteId</c>: la Empresa en posición de Cliente empresarial de ese Centro.</param>
/// <param name="EmpresaId">Empresa del Trabajador, o <c>null</c> si no tiene.</param>
/// <param name="TrabajadorId">Trabajador al que se le exige.</param>
/// <param name="TipoDocumentoId">Tipo exigido.</param>
/// <param name="Estado">Estado del documento efectivo del par (<c>DocumentoEfectivo</c>, Application), o Faltante.</param>
/// <param name="PendienteEnPlataforma">
/// El documento efectivo del par está pendiente en la plataforma CAE de ESTE Centro (sin subir o subido sin validar,
/// <see cref="ReglaPendienteEnPlataforma.CuentaEnElCentro"/>) <b>y el Centro marca el tipo como bloqueante</b>
/// (<see cref="TipoDocumentoCentro.BloqueaAcceso"/>): solo lo obligatorio baja el porcentaje; un Pendiente de un tipo sin esa
/// marca deja el par al día. Siempre <c>false</c> en un Centro sin plataforma.
/// </param>
/// <param name="EsRenuncia">
/// El documento efectivo del par está en renuncia (<see cref="Documento.EsRenuncia"/>): nunca es conforme, sea cual sea
/// su estado de vigencia. <c>false</c> si el par no tiene documento.
/// </param>
public readonly record struct ParDocumentalExigido(
    Guid CentroId,
    Guid ClienteEmpresarialId,
    Guid? EmpresaId,
    Guid TrabajadorId,
    Guid TipoDocumentoId,
    EstadoDocumento Estado,
    bool PendienteEnPlataforma,
    bool EsRenuncia);

/// <summary>
/// Un par Empresa × TipoDocumento de ámbito Empresa que un Centro exige hoy a una Empresa con Trabajadores de Asignación
/// activa en él (decisión del propietario, 2026-10-10: el Pendiente de Empresa baja el porcentaje del Centro). Solo entra
/// en el contexto <see cref="ContextoCumplimiento.Centro"/>: los porcentajes de Trabajador, Empresa y Cliente empresarial
/// no lo reciben (los documentos de ámbito Empresa siguen fuera de ellos). Sus campos significan lo mismo que en
/// <see cref="ParDocumentalExigido"/>, salvo que el sujeto es la Empresa y no un Trabajador.
/// </summary>
/// <param name="CentroId">Centro que exige el tipo.</param>
/// <param name="EmpresaId">Empresa a la que se le exige: la de algún Trabajador con Asignación activa en el Centro o la que tiene allí un Pendiente en la plataforma (decisión del 2026-11-08, Centro sin Trabajadores suyos).</param>
/// <param name="TipoDocumentoId">Tipo de ámbito Empresa exigido.</param>
/// <param name="Estado">Estado del documento efectivo del par, o Faltante.</param>
/// <param name="PendienteEnPlataforma">Mismo significado que en <see cref="ParDocumentalExigido.PendienteEnPlataforma"/>.</param>
/// <param name="EsRenuncia">Mismo significado que en <see cref="ParDocumentalExigido.EsRenuncia"/>.</param>
public readonly record struct ParDocumentalDeEmpresaExigido(
    Guid CentroId,
    Guid EmpresaId,
    Guid TipoDocumentoId,
    EstadoDocumento Estado,
    bool PendienteEnPlataforma,
    bool EsRenuncia);

/// <summary>
/// Fracción de cumplimiento: cuántos de los requeridos están al día. <see cref="Porcentaje"/> es <c>null</c> cuando no
/// hay ningún requerido — un 0 % o un 100 % ahí sería engañoso, «sin requisitos» es la lectura correcta.
/// </summary>
public sealed record FraccionCumplimiento(int AlDia, int Requeridos)
{
    public static readonly FraccionCumplimiento SinRequisitos = new(0, 0);

    public int? Porcentaje => Requeridos == 0 ? null : (int)Math.Round(AlDia * 100.0 / Requeridos);

    public static FraccionCumplimiento Sumar(IEnumerable<FraccionCumplimiento> fracciones) =>
        new(fracciones.Sum(f => f.AlDia), fracciones.Sum(f => f.Requeridos));
}

/// <summary>
/// Punto único de la definición de cumplimiento documental: qué cuenta como «al día» (numerador), qué entra en el
/// denominador y de quién se mide cada porcentaje (<see cref="ContextoCumplimiento"/>). Toda superficie que enseña un
/// porcentaje, o una fracción «n/m», lo obtiene de aquí; una copia de estas reglas en otro sitio es el defecto que
/// midió S4 (cinco fórmulas con cifras distintas para los mismos datos) y la vigila
/// <c>ReglasDeNegocioSinCopiasTests</c>.
///
/// <para>
/// <b>Numerador.</b> Un par está al día si el estado de su documento es <see cref="EstadoDocumento.Vigente"/>,
/// <see cref="EstadoDocumento.Proximo"/>, <see cref="EstadoDocumento.Urgente"/> (siguen siendo válidos hoy) o
/// <see cref="EstadoDocumento.SinCaducidad"/> (confirmado que no caduca). También cuenta
/// <see cref="EstadoDocumento.EnToleranciaMensual"/> hasta el último día del plazo. Están fuera:
/// <see cref="EstadoDocumento.Vencido"/>, <see cref="EstadoDocumento.Faltante"/>,
/// <see cref="EstadoDocumento.SinConfirmar"/> y <see cref="EstadoDocumento.EnTolerancia"/> (un estado de contexto que ningún
/// porcentaje recibe hoy: se calculan con el estado de vigencia real, Vencido; que un vencido dentro de la tolerancia cuente
/// como al día es el incremento 2 del porcentaje, en <see cref="EsConforme(ParDocumentalExigido, ContextoCumplimiento)"/>). Lo de «Sin confirmar» NO es la regla de los paneles ni de las incidencias, donde
/// «Sin confirmar» cuenta como al día con aviso (decisión 2026-10-01): en un porcentaje es no conforme (decisión
/// 2026-10-03), porque nadie ha comprobado que el documento valga.
/// </para>
///
/// <para>
/// <b>Pendiente en la plataforma</b> (decisión 2026-10-10): un par cuyo documento vale pero está sin subir o subido sin
/// validar en la plataforma CAE de su Centro (<see cref="ParDocumentalExigido.PendienteEnPlataforma"/>) NO está al día
/// <b>en el porcentaje del Centro</b>: el Trabajador todavía no puede entrar allí. Solo si el Centro marca el tipo
/// «bloquea el acceso» (decisión 3 del 2026-10-10: el anillo cuenta lo obligatorio configurado; un tipo opcional pendiente
/// no lo baja) y solo en ese contexto: cada porcentaje
/// mide su contexto (decisión 2026-10-03), y los de Trabajador, Empresa y Cliente empresarial miden su documentación, no
/// la acreditación en la plataforma de cada Centro. Un Centro sin plataforma no cambia.
/// </para>
///
/// <para>
/// <b>Denominador.</b> Todo par exigido, al día o no, con documento o sin él. «Sin caducidad» entra en los dos lados.
/// </para>
///
/// <para>
/// <b>Fuera del universo, a propósito, hasta que el propietario decida.</b> (1) Los documentos de ámbito Empresa, salvo en
/// el porcentaje del Centro (decisión 2026-10-10: <see cref="ParDocumentalDeEmpresaExigido"/>, <see cref="PorCentro"/>); en
/// los de Trabajador, Empresa y Cliente empresarial siguen fuera. (2) El tratamiento de los
/// documentos históricos sustituidos: no entran (un documento sustituido es historial, <c>DocumentoOperativo</c>) y de
/// los operativos de un par representa el documento efectivo (<c>DocumentoEfectivo</c>: válido hoy, nominativo, emisión
/// más reciente) y no se decide otra.
/// </para>
/// </summary>
public static class CumplimientoDocumental
{
    /// <summary>El numerador: ¿cuenta este estado como «al día» en un porcentaje?</summary>
    public static bool EsConforme(EstadoDocumento estado) => estado is
        EstadoDocumento.SinCaducidad or EstadoDocumento.Vigente or EstadoDocumento.Proximo or EstadoDocumento.Urgente
        or EstadoDocumento.EnToleranciaMensual;

    /// <summary>
    /// El numerador para el documento que representa a un requisito: su estado cuenta como «al día» y no está en renuncia
    /// (<see cref="Documento.EsRenuncia"/>, decisión del 2026-10-17: la renuncia al reconocimiento médico no sustituye al
    /// apto). Úsalo en toda fracción cuyo documento pueda estar en renuncia.
    /// </summary>
    public static bool EsConforme(EstadoDocumento estado, bool esRenuncia) => !esRenuncia && EsConforme(estado);

    /// <summary>
    /// El numerador para un par concreto, con su contexto: el ÚNICO sitio que decide si un par exigido está al día en un
    /// porcentaje de un contexto (<see cref="De"/> y <see cref="PorContexto"/> pasan por aquí). Hoy depende solo del
    /// estado. Aquí es donde entra, cuando exista su dato, el periodo de tolerancia del Cliente empresarial (con override
    /// por Centro; decisión 2026-10-03: un vencido dentro de la tolerancia cuenta como al día): el par ya trae
    /// <see cref="ParDocumentalExigido.ClienteEmpresarialId"/> y <see cref="ParDocumentalExigido.CentroId"/>, y bastará
    /// añadirle la fecha de vencimiento y la tolerancia resuelta. Nada fuera de este método debe decidir «al día» para un
    /// par (los recuentos por estado de los KPI no tienen fecha ni Centro y siguen usando <see cref="EsConforme(EstadoDocumento)"/>).
    /// Ya depende también del contexto en un punto: en el del Centro, un par pendiente en la plataforma de ese Centro no es
    /// conforme si además el Centro marca el tipo como bloqueante (<see cref="ParDocumentalExigido.PendienteEnPlataforma"/>);
    /// en los demás contextos no cuenta. Y en todos los contextos, un documento en renuncia
    /// (<see cref="ParDocumentalExigido.EsRenuncia"/>, decisión del 2026-10-17) nunca es conforme: no sustituye al apto.
    /// </summary>
    public static bool EsConforme(ParDocumentalExigido par, ContextoCumplimiento contexto) =>
        EsConforme(par.Estado, par.EsRenuncia) && !(contexto == ContextoCumplimiento.Centro && par.PendienteEnPlataforma);

    /// <summary>El numerador para un par de Empresa: la misma regla del contexto Centro que <see cref="EsConforme(ParDocumentalExigido, ContextoCumplimiento)"/> (no está en renuncia, el estado vale y no está pendiente en la plataforma).</summary>
    public static bool EsConforme(ParDocumentalDeEmpresaExigido par) =>
        EsConforme(par.Estado, par.EsRenuncia) && !par.PendienteEnPlataforma;

    /// <summary>
    /// La fracción de cada Centro con sus dos universos: los pares Trabajador × Tipo y los pares Empresa × Tipo
    /// (<see cref="ParDocumentalDeEmpresaExigido"/>), todos en el denominador y solo los conformes en el numerador. Un Centro
    /// sin ningún par no aparece.
    /// </summary>
    public static Dictionary<Guid, FraccionCumplimiento> PorCentro(
        IEnumerable<ParDocumentalExigido> paresDeTrabajador, IEnumerable<ParDocumentalDeEmpresaExigido> paresDeEmpresa)
    {
        var resultado = PorContexto(ContextoCumplimiento.Centro, paresDeTrabajador);
        foreach (var grupo in paresDeEmpresa.GroupBy(p => p.CentroId))
        {
            var deEmpresa = new FraccionCumplimiento(grupo.Count(EsConforme), grupo.Count());
            resultado[grupo.Key] = resultado.TryGetValue(grupo.Key, out var deTrabajador)
                ? FraccionCumplimiento.Sumar([deTrabajador, deEmpresa])
                : deEmpresa;
        }

        return resultado;
    }

    /// <summary>Fracción de un conjunto de pares exigidos en un contexto: todos entran en el denominador, solo los conformes (<see cref="EsConforme(ParDocumentalExigido, ContextoCumplimiento)"/>) en el numerador.</summary>
    public static FraccionCumplimiento Evaluar(IEnumerable<ParDocumentalExigido> pares, ContextoCumplimiento contexto)
    {
        var alDia = 0;
        var requeridos = 0;
        foreach (var par in pares)
        {
            requeridos++;
            if (EsConforme(par, contexto)) alDia++;
        }

        return new FraccionCumplimiento(alDia, requeridos);
    }

    /// <summary>Fracción de un conjunto de pares requeridos: todos entran en el denominador, solo los conformes en el numerador.</summary>
    public static FraccionCumplimiento Evaluar(IEnumerable<EstadoDocumento> estados)
    {
        var alDia = 0;
        var requeridos = 0;
        foreach (var estado in estados)
        {
            requeridos++;
            if (EsConforme(estado)) alDia++;
        }

        return new FraccionCumplimiento(alDia, requeridos);
    }

    /// <summary>Lo mismo, con el estado y la renuncia del documento de cada requisito (<see cref="EsConforme(EstadoDocumento, bool)"/>).</summary>
    public static FraccionCumplimiento Evaluar(IEnumerable<(EstadoDocumento Estado, bool EsRenuncia)> documentos)
    {
        var alDia = 0;
        var requeridos = 0;
        foreach (var (estado, esRenuncia) in documentos)
        {
            requeridos++;
            if (EsConforme(estado, esRenuncia)) alDia++;
        }

        return new FraccionCumplimiento(alDia, requeridos);
    }

    /// <summary>Lo mismo, desde recuentos por estado (los KPI agregan en SQL una fila por estado, no una por documento).</summary>
    public static FraccionCumplimiento Evaluar(IEnumerable<(EstadoDocumento Estado, int Cantidad)> conteos)
    {
        var alDia = 0;
        var requeridos = 0;
        foreach (var (estado, cantidad) in conteos)
        {
            requeridos += cantidad;
            if (EsConforme(estado)) alDia += cantidad;
        }

        return new FraccionCumplimiento(alDia, requeridos);
    }

    /// <summary>Fracción de un contexto: los pares exigidos que le pertenecen, medidos con <see cref="EsConforme(ParDocumentalExigido, ContextoCumplimiento)"/>.</summary>
    public static FraccionCumplimiento De(ContextoCumplimiento contexto, Guid id, IEnumerable<ParDocumentalExigido> pares) =>
        Evaluar(pares.Where(p => Pertenece(contexto, id, p)), contexto);

    /// <summary>La fracción de cada contexto presente en los pares. Un contexto sin ningún par exigido no aparece.</summary>
    public static Dictionary<Guid, FraccionCumplimiento> PorContexto(ContextoCumplimiento contexto, IEnumerable<ParDocumentalExigido> pares) =>
        pares
            .Where(p => Clave(contexto, p) is not null)
            .GroupBy(p => Clave(contexto, p)!.Value)
            .ToDictionary(g => g.Key, g => Evaluar(g, contexto));

    private static bool Pertenece(ContextoCumplimiento contexto, Guid id, ParDocumentalExigido par) => Clave(contexto, par) == id;

    private static Guid? Clave(ContextoCumplimiento contexto, ParDocumentalExigido par) => contexto switch
    {
        ContextoCumplimiento.Centro => par.CentroId,
        ContextoCumplimiento.Trabajador => par.TrabajadorId,
        ContextoCumplimiento.Empresa => par.EmpresaId,
        ContextoCumplimiento.ClienteEmpresarial => par.ClienteEmpresarialId,
        _ => throw new ArgumentOutOfRangeException(nameof(contexto), contexto, "Contexto de cumplimiento desconocido.")
    };
}
