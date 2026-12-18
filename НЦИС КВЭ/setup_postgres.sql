DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'ncis') THEN
        CREATE ROLE ncis LOGIN PASSWORD 'ncis_local_2026';
    ELSE
        ALTER ROLE ncis WITH LOGIN PASSWORD 'ncis_local_2026';
    END IF;
END
$$;

SELECT 'CREATE DATABASE ncis_kve OWNER ncis'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'ncis_kve')\gexec

ALTER DATABASE ncis_kve OWNER TO ncis;
