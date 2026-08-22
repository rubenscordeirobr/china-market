-- Executado apenas na primeira inicialização do volume
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS timescaledb;
CREATE EXTENSION IF NOT EXISTS pgcrypto;      -- gen_random_uuid()

-- Banco separado para o Hangfire (isola tabelas de job do schema de domínio)
SELECT 'CREATE DATABASE chinamarket_hangfire OWNER ' || current_user
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'chinamarket_hangfire')\gexec
