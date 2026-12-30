namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>En el turno de B032, tras añadir las columnas y antes de retirarlas al revertir.</summary>
internal static class ExclusionPeriodoEnGeneral
{
    private const string Quitar = """
        ALTER TABLE public."ContratosAcceso" DROP CONSTRAINT "EX_ContratosAcceso_GeneralUnicoPorCentro";

        """;

    // La última fila abierta puede tener una Participación de un solo día.
    // También en ese caso se reserva la vigencia completa del contrato general.
    public const string Aplicar = Quitar + """
        ALTER TABLE public."ContratosAcceso"
            ADD CONSTRAINT "EX_ContratosAcceso_GeneralUnicoPorCentro"
            EXCLUDE USING gist ("TenantId" WITH =, "CentroId" WITH =, "ContratoGeneralId" WITH <>,
                daterange(coalesce("InicioGeneralSiAcotado", "FechaInicio"),
                    CASE WHEN "InicioGeneralSiAcotado" IS NULL THEN "FechaFin" ELSE "FinGeneralSiAcotado" END, '[]') WITH &&)
            WHERE ("ContratoGeneralId" IS NOT NULL AND NOT "EstaEliminado" AND "FechaCierreReal" IS NULL
                   AND "Estado" IN ('PendienteDeConfirmar', 'Activo', 'Suspendido'));
        """;

    public const string Revertir = """
        LOCK TABLE public."ContratosAcceso" IN ACCESS EXCLUSIVE MODE;
        DO $b032$
        BEGIN
            IF EXISTS (SELECT FROM public."ContratosAcceso" WHERE "InicioGeneralSiAcotado" IS NOT NULL) THEN
                RAISE EXCEPTION 'B032: hay periodos propios que se perderían al revertir.';
            END IF;
        END
        $b032$;

        """ + Quitar + AnadeContratoGeneralYLimites.ContratoGeneralUnico;
}
