-- Retirado para que el estado de la escritura y el historial de EF cambien juntos.
-- Véase 20261229030000_AbreEscrituraCertificadosInbound. Este guion antiguo nunca debe comunicar éxito.
\set ON_ERROR_STOP on
DO $retirado$
BEGIN
    RAISE EXCEPTION 'Use el Down de 20261229030000_AbreEscrituraCertificadosInbound.';
END
$retirado$;
