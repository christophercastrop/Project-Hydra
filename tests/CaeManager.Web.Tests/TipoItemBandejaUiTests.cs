using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Bandeja;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un RequisitoPendiente es siempre un Trabajador bloqueado en un Centro (corrección del propietario, 2026-10-03): también
/// el recién dado de alta sin documentación, que sustituye a la advertencia de «alta nueva» del 2026-08-16. «Bloqueado» es
/// un estado del Trabajador, no del Centro: el rótulo no dice «Bloquea el centro».
/// </summary>
public class TipoItemBandejaUiTests
{
    private static ItemBandejaDto Requisito() => new(
        Id: "requisito-1", Tipo: TipoItemBandeja.RequisitoPendiente, Titulo: "PSS firmado — Ana García",
        Subtitulo: "Centro Sur", Fecha: null, TrabajadorId: Guid.NewGuid(), CentroId: Guid.NewGuid(),
        DocumentoId: null, TipoDocumentoId: Guid.NewGuid(), RequisitoId: null);

    [Fact]
    public void Un_requisito_pendiente_usa_tono_de_peligro()
    {
        TipoItemBandejaUi.Tono(Requisito()).Should().Be(TonoBadge.Peligro);
    }

    [Fact]
    public void Un_requisito_pendiente_dice_trabajador_bloqueado_no_bloquea_el_centro()
    {
        TipoItemBandejaUi.Texto(Requisito()).Should().Be("Trabajador bloqueado");
    }

    [Fact]
    public void Un_requisito_pendiente_ofrece_ver_el_requisito()
    {
        TipoItemBandejaUi.TextoAccion(Requisito()).Should().Be("Ver requisito");
    }

    [Fact]
    public void Una_acreditacion_rechazada_por_plataforma_es_peligro_y_ofrece_corregir_en_la_plataforma()
    {
        var item = new ItemBandejaDto(
            Id: "plataforma-1", Tipo: TipoItemBandeja.PlataformaRechazada, Titulo: "Formación 60h",
            Subtitulo: "Iker — Ilegible", Fecha: null, TrabajadorId: Guid.NewGuid(), CentroId: null,
            DocumentoId: Guid.NewGuid(), TipoDocumentoId: Guid.NewGuid(), RequisitoId: null, ProveedorNombre: "Dokify");

        TipoItemBandejaUi.Tono(item).Should().Be(TonoBadge.Peligro);
        TipoItemBandejaUi.Texto(item).Should().Be("Rechazada por plataforma");
        TipoItemBandejaUi.TextoAccion(item).Should().Be("Corregir en Dokify");
    }

    /// <summary>
    /// Mi trabajo Gen2 (multi-Tenant): estos dos tipos solo los emite
    /// ObtenerMiTrabajoAgregadoQueryHandler, nunca Nivel 0 — sin sus propios
    /// casos aquí, caerían en el "_ =>" genérico de Tono/Texto/TextoAccion
    /// sin que ningún test lo notara.
    /// </summary>
    [Fact]
    public void Proximo_y_seguimiento_tienen_tono_neutro_y_texto_propio()
    {
        var proximo = new ItemBandejaDto(
            Id: "proximo-1", Tipo: TipoItemBandeja.VencimientoProximo, Titulo: "Apto médico",
            Subtitulo: "Ana García", Fecha: new DateOnly(2026, 10, 1), TrabajadorId: Guid.NewGuid(), CentroId: null,
            DocumentoId: Guid.NewGuid(), TipoDocumentoId: Guid.NewGuid(), RequisitoId: null);
        var seguimiento = new ItemBandejaDto(
            Id: "seguimiento-1", Tipo: TipoItemBandeja.EnPlataformaSeguimiento, Titulo: "Formación 60h",
            Subtitulo: "Iker Etxeberria", Fecha: null, TrabajadorId: Guid.NewGuid(), CentroId: null,
            DocumentoId: Guid.NewGuid(), TipoDocumentoId: Guid.NewGuid(), RequisitoId: null, ProveedorNombre: "Dokify");

        TipoItemBandejaUi.Tono(proximo).Should().Be(TonoBadge.Neutro);
        TipoItemBandejaUi.Texto(proximo).Should().Be("Por vencer");
        TipoItemBandejaUi.TextoAccion(proximo).Should().Be("Ver documento");

        TipoItemBandejaUi.Tono(seguimiento).Should().Be(TonoBadge.Neutro);
        TipoItemBandejaUi.Texto(seguimiento).Should().Be("En plataforma");
        TipoItemBandejaUi.TextoAccion(seguimiento).Should().Be("Ver en Dokify");
    }

    /// <summary>
    /// P12: la acreditación vencida en plataforma es un bloqueo (rojo, como
    /// Vencido) cuya acción es renovarla en esa plataforma, no reclamarla.
    /// </summary>
    [Fact]
    public void Vencida_en_plataforma_tiene_tono_de_peligro_texto_propio_y_accion_en_la_plataforma()
    {
        var vencida = new ItemBandejaDto(
            Id: "plataforma-vencida-1", Tipo: TipoItemBandeja.PlataformaVencida, Titulo: "Formación 60h",
            Subtitulo: "Iker Etxeberria", Fecha: new DateOnly(2026, 9, 1), TrabajadorId: Guid.NewGuid(), CentroId: null,
            DocumentoId: Guid.NewGuid(), TipoDocumentoId: Guid.NewGuid(), RequisitoId: null, ProveedorNombre: "Dokify");

        TipoItemBandejaUi.Tono(vencida).Should().Be(TonoBadge.Peligro);
        TipoItemBandejaUi.Texto(vencida).Should().Be("Vencida en plataforma");
        TipoItemBandejaUi.TextoAccion(vencida).Should().Be("Renovar en Dokify");
        TipoItemBandejaUi.EsReclamable(vencida).Should().BeFalse();
    }

    private static ItemBandejaDto Item(TipoItemBandeja tipo, Guid? trabajadorId, Guid? tipoDocumentoId) => new(
        Id: "item-1", Tipo: tipo, Titulo: "t", Subtitulo: "s", Fecha: null,
        TrabajadorId: trabajadorId, CentroId: null, DocumentoId: null, TipoDocumentoId: tipoDocumentoId, RequisitoId: null);

    /// <summary>
    /// U-2 (plan nocturno 2026-09-02): EsReclamable es el gate que decide si
    /// Bandeja ofrece el botón "Reclamar" en un ítem. Solo Faltante/Vencido/
    /// Urgente son documentos de Trabajador reclamables por email hoy — el
    /// resto de tipos son otra clase de trabajo (revisión IA, requisito de
    /// centro, visita, detección de personal, plataforma del cliente).
    /// </summary>
    [Theory]
    [InlineData(TipoItemBandeja.Faltante, true)]
    [InlineData(TipoItemBandeja.Vencido, true)]
    [InlineData(TipoItemBandeja.Urgente, true)]
    [InlineData(TipoItemBandeja.RequisitoPendiente, false)]
    [InlineData(TipoItemBandeja.RevisionIa, false)]
    [InlineData(TipoItemBandeja.VisitaUrgente, false)]
    [InlineData(TipoItemBandeja.SugerenciaVisitaUrgente, false)]
    [InlineData(TipoItemBandeja.DeteccionPendiente, false)]
    [InlineData(TipoItemBandeja.PlataformaPendiente, false)]
    [InlineData(TipoItemBandeja.PlataformaRechazada, false)]
    public void EsReclamable_solo_es_true_para_Faltante_Vencido_o_Urgente_con_trabajador_y_tipo_de_documento(
        TipoItemBandeja tipo, bool esperado)
    {
        TipoItemBandejaUi.EsReclamable(Item(tipo, Guid.NewGuid(), Guid.NewGuid())).Should().Be(esperado);
    }

    [Fact]
    public void EsReclamable_es_false_sin_TrabajadorId_aunque_el_tipo_sea_reclamable()
    {
        // VisitaUrgente/SugerenciaVisitaUrgente son justo los tipos Faltante-
        // adyacentes sin Trabajador — sin este guard, EsReclamable ofrecería
        // "Reclamar" sobre un ítem que EnviarReclamacionCommand no sabría a
        // quién pedir.
        TipoItemBandejaUi.EsReclamable(Item(TipoItemBandeja.Faltante, trabajadorId: null, Guid.NewGuid())).Should().BeFalse();
    }

    /// <summary>
    /// Un Centro puede adelantar la fecha del ítem, pero lo que se envía mira la fecha propia del documento: si esa cae lejos o está
    /// sin confirmar, el cajón se abriría sin él.
    /// </summary>
    [Theory]
    [InlineData(200, false)]
    [InlineData(20, true)]
    [InlineData(null, false)]
    public void EsReclamable_mira_la_fecha_propia_del_documento_cuando_la_adelanta_un_Centro(int? diasDeLaPropia, bool esperado)
    {
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        var item = Item(TipoItemBandeja.Vencido, Guid.NewGuid(), Guid.NewGuid()) with
        {
            Fecha = hoy.AddDays(-1),
            Adelanto = new(diasDeLaPropia is { } dias ? hoy.AddDays(dias) : null,
                [new(Guid.NewGuid(), "Planta Norte", hoy.AddDays(-1), Guid.NewGuid())])
        };

        TipoItemBandejaUi.EsReclamable(item).Should().Be(esperado);
    }

    [Fact]
    public void EsReclamable_es_false_sin_TipoDocumentoId()
    {
        TipoItemBandejaUi.EsReclamable(Item(TipoItemBandeja.Vencido, Guid.NewGuid(), tipoDocumentoId: null)).Should().BeFalse();
    }

    /// <summary>
    /// P9 (2026-09-18, Project-Hydra-Negocio/tecnico/CAPA-USUARIO-AVANZADO-TALVEG.md § 6.1 quinquies):
    /// «solo la vigencia es copiable», con excepción acotada de Detección/
    /// Revisión IA. Medido contra ObtenerBandejaGestorQueryHandler qué
    /// representa Fecha en cada tipo (ver el comentario largo de
    /// TipoItemBandejaUi.EsFechaCopiable): solo VisitaUrgente y
    /// SugerenciaVisitaUrgente llevan una fecha que no es ni vigencia ni la
    /// excepción (FechaInicio/FechaInicioSugerida). Faltante/Vencido/Urgente
    /// SÍ deben seguir siendo copiables — es vigencia real (FechaVencimiento)
    /// — y restringir a solo RevisionIa/DeteccionPendiente, como decía la
    /// redacción literal del hallazgo, les habría quitado la copia sin motivo.
    /// </summary>
    [Theory]
    [InlineData(TipoItemBandeja.Faltante, true)]
    [InlineData(TipoItemBandeja.Vencido, true)]
    [InlineData(TipoItemBandeja.Urgente, true)]
    [InlineData(TipoItemBandeja.RequisitoPendiente, true)]
    [InlineData(TipoItemBandeja.RevisionIa, true)]
    [InlineData(TipoItemBandeja.VisitaUrgente, false)]
    [InlineData(TipoItemBandeja.SugerenciaVisitaUrgente, false)]
    [InlineData(TipoItemBandeja.DeteccionPendiente, true)]
    [InlineData(TipoItemBandeja.PlataformaPendiente, true)]
    [InlineData(TipoItemBandeja.PlataformaRechazada, true)]
    public void EsFechaCopiable_es_false_solo_para_VisitaUrgente_y_SugerenciaVisitaUrgente(
        TipoItemBandeja tipo, bool esperado)
    {
        TipoItemBandejaUi.EsFechaCopiable(Item(tipo, Guid.NewGuid(), Guid.NewGuid())).Should().Be(esperado);
    }
}
