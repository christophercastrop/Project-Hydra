using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Web.Features.Inbound.Configuracion.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;

public sealed class LogicaReglasAviso(IStringLocalizer<TextosReglasAviso> textos)
{
    public static readonly EstadoParaAvisoInbound[] EstadosElegibles =
    [
        EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.PendienteDeSubir,
        EstadoParaAvisoInbound.Incompleto, EstadoParaAvisoInbound.EnTolerancia,
    ];

    public static readonly DayOfWeek[] Dias =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    public static readonly string[] Variables = ["{Empresa contratista}", "{Centro}", "{requerimiento}", "{fecha de vencimiento}"];

    public (string Asunto, string Cuerpo) Plantilla(DisparadorAvisoInbound disparador) =>
        (textos["Asunto" + disparador], textos["Cuerpo" + disparador]);

    public string Cuando(AjustesReglaAviso r)
    {
        var cada = r.RepetirCadaDias == 1 ? textos["Diario"] : textos["CadaDias", r.RepetirCadaDias];
        switch (r.Disparador)
        {
            case DisparadorAvisoInbound.Vencimiento:
                if (r.DiasUmbral == 0) return textos["AlVencer"];
                var antes = r.DiasUmbral == 1 ? textos["UnDiaAntes"] : textos["DiasAntes", r.DiasUmbral];
                return r.RepetirCadaDias > 0 ? textos["HastaVencer", antes, cada] : antes;
            case DisparadorAvisoInbound.EstadoDelRequerimiento:
                var estados = string.Join(", ", r.Estados.Select(e => textos[e.ToString()].Value));
                return r.RepetirCadaDias == 0 ? textos["UnaVez", estados] : textos["Mientras", cada, estados];
            case DisparadorAvisoInbound.DocumentoNuevo:
                return textos["AlRecibir"];
            default:
                return textos["Semanal", textos["Dia" + r.DiaResumen]];
        }
    }

    public string? Motivo(BorradorRegla d)
    {
        if (d.TodosLosCentros && d.HayCentrosOcultos) return textos["TodosConOcultos"];
        if (!d.TodosLosCentros && d.Centros.Count == 0 && !d.HayCentrosOcultos) return textos["FaltaCentro"];
        if (string.IsNullOrWhiteSpace(d.Nombre)) return textos["FaltaNombre"];
        if (!ReglaAvisoInbound.EsNombreValido(d.Nombre)) return textos["NombreInvalido"];
        if (d.Disparador == DisparadorAvisoInbound.Vencimiento
            && (d.Dias is not (>= 0 and <= 90) || d.Repeticion is not (>= 0 and <= 30)))
            return textos["FaltaUmbral"];
        if (d.Disparador == DisparadorAvisoInbound.EstadoDelRequerimiento)
        {
            var inmediato = d.DeSerie && d.Repeticion == 0 && d.Estados.ToHashSet()
                .SetEquals([EstadoParaAvisoInbound.Rechazado, EstadoParaAvisoInbound.Incompleto]);
            if (!inmediato && (d.Estados.Count == 0 || d.Repeticion is not (>= 1 and <= 30)))
                return textos["FaltaEstado"];
        }
        if (!d.PorCorreo && !d.AlIniciarSesion) return textos["FaltaCanal"];
        if (string.IsNullOrWhiteSpace(d.Asunto) || d.Asunto.EnumerateRunes().Count() > 200 || d.Asunto.Any(char.IsControl))
            return textos["FaltaAsunto"];
        if (string.IsNullOrWhiteSpace(d.Cuerpo) || d.Cuerpo.EnumerateRunes().Count() > 4000)
            return textos["FaltaCuerpo"];
        return null;
    }

    public string Sustituir(string texto) =>
        System.Text.RegularExpressions.Regex.Replace(texto, @"\{[^}]+\}", m => m.Value switch
        {
            "{Empresa contratista}" => "Montajes Moncayo S.L.",
            "{Centro}" => textos["CentroEjemplo"],
            "{requerimiento}" => textos["Ejemplo"],
            "{fecha de vencimiento}" => "25/11/2026",
            _ => m.Value,
        });
}

public sealed class BorradorRegla
{
    public ReferenciaReglaAviso? Referencia { get; init; }
    public bool Nueva => Referencia is null;
    public bool DeSerie { get; init; }
    public bool ParaEmpresa { get; init; }
    public bool HayCentrosOcultos { get; init; }
    public string Nombre { get; set; } = string.Empty;
    public DisparadorAvisoInbound Disparador { get; set; } = DisparadorAvisoInbound.Vencimiento;
    // CampoTexto necesita recibir el texto tal cual. Validar y guardar leen el entero sin reescribir «05» como «5».
    internal string TextoDias { get; set; } = "15";
    internal string TextoRepeticion { get; set; } = "0";
    public int? Dias { get => Entero(TextoDias); set => TextoDias = Numero(value); }
    public int? Repeticion { get => Entero(TextoRepeticion); set => TextoRepeticion = Numero(value); }
    public List<EstadoParaAvisoInbound> Estados { get; set; } = [];
    public DayOfWeek DiaResumen { get; set; } = DayOfWeek.Monday;
    public bool PorCorreo { get; set; } = true;
    public bool AlIniciarSesion { get; set; } = true;
    public bool TodosLosCentros { get; set; } = true;
    public List<Guid> Centros { get; set; } = [];
    public string Asunto { get; set; } = string.Empty;
    public string Cuerpo { get; set; } = string.Empty;

    private static string Numero(int? n) => n?.ToString() ?? string.Empty;

    private static int? Entero(string v) => int.TryParse(v, out var n) ? n : null;

    public static BorradorRegla De(ReglaAvisoDto regla)
    {
        var r = regla.Ajustes;
        return new()
        {
            Referencia = regla.Referencia,
            HayCentrosOcultos = regla.HayCentrosOcultos,
            DeSerie = r.DeSerie,
            Nombre = r.Nombre,
            Disparador = r.Disparador,
            Dias = r.DiasUmbral,
            Repeticion = r.RepetirCadaDias,
            Estados = [.. r.Estados],
            DiaResumen = r.DiaResumen ?? DayOfWeek.Monday,
            ParaEmpresa = r.ParaEmpresa,
            PorCorreo = r.PorCorreo,
            AlIniciarSesion = r.AlIniciarSesion,
            TodosLosCentros = r.TodosLosCentros,
            Centros = [.. r.Centros],
            Asunto = r.Asunto,
            Cuerpo = r.Cuerpo,
        };
    }

    public AjustesReglaAviso APublica() => new(
        Nombre.Trim(), DeSerie, Disparador,
        Disparador == DisparadorAvisoInbound.Vencimiento ? Dias ?? 0 : 0,
        Disparador is DisparadorAvisoInbound.Vencimiento or DisparadorAvisoInbound.EstadoDelRequerimiento ? Repeticion ?? 0 : 0,
        Disparador == DisparadorAvisoInbound.EstadoDelRequerimiento ? Estados.ToArray() : [],
        Disparador == DisparadorAvisoInbound.ResumenPeriodico ? DiaResumen : null, false,
        PorCorreo, AlIniciarSesion, TodosLosCentros, TodosLosCentros ? [] : Centros.ToArray(), Asunto, Cuerpo);
}
