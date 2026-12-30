"""Stream candidate values from a local Tableau extract to AddressExtractor."""
import sys

try:
    from tableauhyperapi import Connection, HyperProcess, TableName, Telemetry, TypeTag
except ImportError:
    sys.exit(f'Install the Tableau Hyper API with "{sys.executable}" -m pip install tableauhyperapi')


def read_extract(connection):
    # Only stored tables. Never run queries from the Tableau data source XML.
    tables = connection.execute_list_query("""
        SELECT n.nspname, c.relname
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind = 'r' AND n.nspname <> 'pg_catalog'
    """)
    for schema, name in tables:
        table = TableName(schema, name)
        for column in connection.catalog.get_table_definition(table).columns:
            if column.type.tag not in (TypeTag.TEXT, TypeTag.VARCHAR, TypeTag.CHAR, TypeTag.JSON):
                continue

            # Hyper quotes the identifiers. Filter one column at a time in the
            # engine so only potential matches cross the process boundary.
            value = f"CAST({column.name} AS TEXT)"
            with connection.execute_query(f"SELECT {value} FROM {table} WHERE {value} LIKE '%@%'") as rows:
                for (text,) in rows:
                    print(text)


if __name__ == "__main__":
    with HyperProcess(Telemetry.DO_NOT_SEND_USAGE_DATA_TO_TABLEAU, parameters={"log_config": ""}) as hyper:
        with Connection(hyper.endpoint, sys.argv[1]) as database:
            read_extract(database)
