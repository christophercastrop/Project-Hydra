using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-22, PR 2: escritura de <c>cae_app_runtime</c> sobre <c>VeredictosInbound</c>, ahora que tiene consumidor
    /// (<c>RegistrarVeredictoInboundCommand</c>, <c>DeshacerVeredictoInboundCommand</c> y la materialización de
    /// <c>RegistrarEvidenciaInboundCommand</c>, los tres con comprobación de cartera). <c>INSERT</c> de la fila y <c>UPDATE</c>
    /// solo de las columnas de la transición; ese <c>UPDATE</c> por columnas es también el que permite el <c>FOR UPDATE</c> de
    /// la materialización. Nunca <c>DELETE</c>, ni nada para Soporte TALVEG o el aprovisionamiento: un veredicto deshecho se
    /// conserva como hecho (<see cref="AnadeVeredictosInbound"/>). Sin cambios de modelo.
    /// <para>
    /// Con la escritura, el disparador <c>TR_VeredictosInbound_SoloAvanza</c> gana una guarda en la transición a Materializado
    /// (<see cref="ComprobacionEvidenciaCoherente"/>): la evidencia enlazada tiene que ser la del mismo par y decir lo mismo que
    /// el veredicto, con su autor (quien dio el veredicto), su sentido (Aceptada para Validar; Rechazada con la misma causa,
    /// el mismo motivo y el mismo autor para Rechazar), la huella del original, el tipo, el Tenant de origen y las fechas
    /// vistas, sin eliminar y nacida después de la ventana de Deshacer. «Nacida» es <c>CreadoEnUtc</c>, que runtime no puede
    /// cambiar después del alta (su UPDATE de <c>EvidenciasInbound</c> es por columnas y no la incluye, como tampoco
    /// <c>EstaEliminado</c>), y no <c>ValidadaEnUtc</c>, que sí puede: una evidencia anterior con la fecha de validación
    /// reescrita no pasa. El valor del alta lo pone la aplicación (no hay disparador que lo fije al reloj de la base). Si no,
    /// <c>TR_VeredictosInbound_EvidenciaCoherente</c>. La guarda no decide la autoridad de quien materializa (capacidad
    /// <c>ValidarInbound</c> y Asignación de Cartera): esa sigue en Application, como en el resto de Inbound (decisión de
    /// arquitectura de esta PR, declarada en ella). La vía del veredicto (Manual o Lote) no tiene columna en la evidencia y no se
    /// compara. El resto del disparador es el de <see cref="AnadeVeredictosInbound"/>, sin cambios: el Up lo reemplaza con la
    /// guarda añadida y el Down lo deja como estaba.
    /// </para>
    /// </summary>
    public partial class ConcedeEscrituraVeredictosInbound : Migration
    {
        public const string Concede =
            """
            GRANT INSERT ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            """;

        public const string Retira =
            """
            REVOKE UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" FROM cae_app_runtime;
            REVOKE INSERT ON TABLE public."VeredictosInbound" FROM cae_app_runtime;
            """;

        /// <summary>
        /// La guarda que se añade al final de la rama Materializado del disparador, después de las del plazo y de la hora. Sin
        /// la evidencia (otro par, otro Tenant o inexistente) también falla: no espera a la FK.
        /// </summary>
        public static readonly string ComprobacionEvidenciaCoherente =
            """
                    IF NOT EXISTS (
                        SELECT 1 FROM public."EvidenciasInbound" e
                         WHERE e."TenantId" = OLD."TenantId"
                           AND e."ContratoAccesoId" = OLD."ContratoAccesoId"
                           AND e."DocumentoOrigenId" = OLD."DocumentoOrigenId"
                           AND e."Id" = NEW."EvidenciaId"
                           AND e."TenantOrigenId" = OLD."TenantOrigenId"
                           AND e."TipoDocumentoId" = OLD."TipoDocumentoId"
                           AND e."HuellaSha256" IS NOT DISTINCT FROM OLD."HuellaOriginalSha256"
                           AND e."FechaEmision" = OLD."FechaEmisionVista"
                           AND e."FechaVencimiento" IS NOT DISTINCT FROM OLD."FechaVencimientoVista"
                           AND e."ValidadaPorUsuarioId" = OLD."RegistradoPorUsuarioId"
                           AND e."CreadoEnUtc" > OLD."EfectivoDesdeUtc"
                           AND NOT e."EstaEliminado"
                           AND ((OLD."Tipo" = 'Validado' AND e."Estado" = 'Aceptada'
                                 AND e."CausaRechazo" IS NULL AND e."MotivoRechazo" IS NULL AND e."RechazadaPorUsuarioId" IS NULL)
                             OR (OLD."Tipo" = 'Rechazado' AND e."Estado" = 'Rechazada'
                                 AND e."CausaRechazo" = OLD."CausaRechazo" AND e."MotivoRechazo" = OLD."MotivoRechazo"
                                 AND e."RechazadaPorUsuarioId" = OLD."RegistradoPorUsuarioId"
                                 AND e."RechazadaEnUtc" > OLD."EfectivoDesdeUtc"))) THEN
                        RAISE EXCEPTION 'El veredicto % solo se materializa con la evidencia de su par que dice lo mismo que él.', OLD."Id"
                            USING ERRCODE = 'check_violation', CONSTRAINT = 'TR_VeredictosInbound_EvidenciaCoherente';
                    END IF;

            """.ReplaceLineEndings("\n");

        // La rama siguiente a la de Materializado en el disparador de AnadeVeredictosInbound: la guarda va justo antes.
        private const string AnclaDescartado = "    ELSIF NEW.\"Estado\" = 'Descartado' THEN\n";

        /// <summary>
        /// La función del disparador tal como la dejó <see cref="AnadeVeredictosInbound"/>, como <c>CREATE OR REPLACE</c>: la
        /// del Down. Se toma de esa migración para que el Down la deje exactamente como estaba.
        /// </summary>
        public static readonly string FuncionAnterior = FuncionDe(AnadeVeredictosInbound.TablaVeredictos);

        /// <summary>La misma función con <see cref="ComprobacionEvidenciaCoherente"/>: la del Up.</summary>
        public static readonly string FuncionConEvidenciaCoherente = ConGuarda(FuncionAnterior);

        private static string FuncionDe(string sql)
        {
            const string inicio = "CREATE FUNCTION public.veredicto_inbound_solo_avanza() RETURNS trigger";
            const string fin = "$$;\n";
            var desde = sql.IndexOf(inicio, System.StringComparison.Ordinal);
            var hasta = desde < 0 ? -1 : sql.IndexOf(fin, desde, System.StringComparison.Ordinal);
            if (desde < 0 || hasta < 0)
                throw new System.InvalidOperationException("No se encuentra la función del disparador en AnadeVeredictosInbound.");
            return "CREATE OR REPLACE" + sql[(desde + "CREATE".Length)..(hasta + fin.Length)];
        }

        private static string ConGuarda(string funcion)
        {
            var posicion = funcion.IndexOf(AnclaDescartado, System.StringComparison.Ordinal);
            if (posicion < 0 || funcion.IndexOf(AnclaDescartado, posicion + 1, System.StringComparison.Ordinal) >= 0)
                throw new System.InvalidOperationException("La rama Descartado del disparador no aparece exactamente una vez.");
            return funcion.Insert(posicion, ComprobacionEvidenciaCoherente);
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Concede);
            migrationBuilder.Sql(FuncionConEvidenciaCoherente);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(FuncionAnterior);
            migrationBuilder.Sql(Retira);
        }
    }
}
