CREATE SCHEMA ext;
CREATE SCHEMA no_proc;      -- no procedures in this schema, only types
CREATE SCHEMA :owner;     -- for test, needs to match the username

ALTER ROLE :owner IN DATABASE :dbname SET search_path TO :owner;
SET search_path to :owner;

CREATE TYPE app_status AS ENUM
(
    'pending',
    'active',
    'hold',
    'half-reviewed',
    '13 digits'
);

CREATE TYPE mapped AS ENUM
(
    'Debit',
    'Credit'
);

CREATE TYPE no_proc.package AS ENUM
(
    'open',
    'sealed',
    'enclosed'
);

-- not used (directly or indirectly) in any procedure
CREATE TYPE useless_enum AS ENUM
(
    'okay',
    'taken',
    'rigged'
);

CREATE TYPE indirectly_used_enum AS ENUM
(
    'first',
    'second',
    'put-out',
    '2 digit'
);

CREATE TYPE indirectly_used_type AS
(
    sign char(5),
    is_on bool,
    "order" indirectly_used_enum
);

-- not used (directly or indirectly) in any procedure
CREATE TYPE useless_struct AS
(
    status useless_enum,
    name varchar(50)
);

CREATE TYPE city_locale AS      -- matched by specified .NET class, not to be generated
(
    city varchar(50),
    province varchar(50)
);

CREATE TABLE ext.Persons
(
    id uuid PRIMARY KEY,
    lastname varchar(50),
    firstname varchar(50),
    dob date,
    tab_num bigint,
    status app_status,
    effect int DEFAULT 0
);

CREATE TABLE Rooms
(
    id int PRIMARY KEY,
    name varchar(30),
    extents int[]
);

CREATE TABLE Own
(
    id_person uuid,
    id_room int
);

CREATE TABLE Depts
(
    id int,
    id_parent int,
    name varchar(20)
);

CREATE TABLE VoidThings
(
    id serial PRIMARY KEY,
    category varchar(30),
    height int,
    stub int
);

CREATE TYPE monetary AS
(
    amount numeric,
    id_currency int
);

CREATE TYPE payment AS
(
    paid monetary,
    date date,
    indi indirectly_used_type[]
);

CREATE TABLE financial_history
(
    id int,
    diff payment
);

CREATE TABLE sensitive
(
    id serial PRIMARY KEY,
    hash bytea,     -- no encryption
    enc_pi_payer bytea     -- encrypted
);

INSERT INTO financial_history VALUES
(
    76,
    (
        (562.30, 2),
        '2019-08-21',
        array[('high', false, 'second'), ('mid', true, 'first')]::indirectly_used_type[]
    )
);

CREATE TABLE Aggre
(
    v_int int,
    v_small smallint,
    v_big bigint,
    v_numeric numeric,
    v_money money,
    v_real real
);

INSERT INTO Depts VALUES (1, null, 'Administration');
INSERT INTO Depts VALUES (2, 1, 'Operation');
INSERT INTO Depts VALUES (3, 1, 'Strategy');
INSERT INTO Depts VALUES (4, 1, 'Legal');
INSERT INTO Depts VALUES (5, 2, 'Accounting');
INSERT INTO Depts VALUES (6, 2, 'Storage');
INSERT INTO Depts VALUES (7, 2, 'HR');
INSERT INTO Depts VALUES (8, 3, 'Marketing');
INSERT INTO Depts VALUES (9, 3, 'Sales');
INSERT INTO Depts VALUES (10, 3, 'SMM');

INSERT INTO ext.Persons VALUES ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 'Borduk',   'Petro', '1946-07-07', 1005, 'active');
INSERT INTO ext.Persons VALUES ('4EF2FCF9-8F5B-41C3-8127-1A1C464BB10A', 'Stasuk',   'Pablo', '1952-10-05', null, null);
INSERT INTO ext.Persons VALUES ('BBF7C3E7-408D-485A-B21C-78BA300B0EF1', 'Porosuk',  'Sergio',        null, 1015, 'pending');
INSERT INTO ext.Persons VALUES ('A581E1EB-24DF-4C31-A428-14857EC29E7D', 'Krasuk',   'Stan',  '1984-06-09', 1034, 'active');
INSERT INTO ext.Persons VALUES ('731B7BD8-AEEA-4A67-80C7-3A9E666F1FDA', 'Pevshitz', null,    '1988-12-05', 1089, 'hold');

INSERT INTO Rooms VALUES (2, 'Ontario');
INSERT INTO Rooms VALUES (9, 'Board');
INSERT INTO Rooms VALUES (12, 'Reception');
INSERT INTO Rooms VALUES (13, 'HR');
INSERT INTO Rooms VALUES (20, 'Kitchen');

INSERT INTO Own VALUES ('731B7BD8-AEEA-4A67-80C7-3A9E666F1FDA', 2);
INSERT INTO Own VALUES ('731B7BD8-AEEA-4A67-80C7-3A9E666F1FDA', 12);
INSERT INTO Own VALUES ('4EF2FCF9-8F5B-41C3-8127-1A1C464BB10A', 9);
INSERT INTO Own VALUES ('4EF2FCF9-8F5B-41C3-8127-1A1C464BB10A', 12);
INSERT INTO Own VALUES ('4EF2FCF9-8F5B-41C3-8127-1A1C464BB10A', 20);
INSERT INTO Own VALUES ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 12);
INSERT INTO Own VALUES ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 20);
INSERT INTO Own VALUES ('A581E1EB-24DF-4C31-A428-14857EC29E7D', 2);

INSERT INTO Aggre
(
    v_int,
    v_small,
    v_big,
    v_numeric,
    v_money,
    v_real
)
VALUES
(
    1, -- v_int,
    1, -- v_small,
    1, -- v_big,
    1, -- v_numeric,
    1, -- v_money,
    1  -- v_real
);

-- DROP PROCEDURE Persons_GetAll;
CREATE PROCEDURE Persons_GetAll (INOUT Users refcursor, INOUT ownership refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN Users FOR
    SELECT  ROW_NUMBER() OVER (ORDER BY dob, lastname) AS num,
            *
    FROM ext.Persons
    ORDER BY id
    ;

    OPEN ownership FOR
    SELECT  P.lastname,
            CASE WHEN VALUES.id NOTNULL THEN ROW_NUMBER ( /* number rooms for each owner */ ) OVER (PARTITION BY P.id ORDER BY VALUES.id) END num,
            VALUES.*
    FROM ext.Persons AS P
        LEFT JOIN Own ON Own.id_person = P.id
        LEFT JOIN Rooms VALUES ON VALUES.id = Own.id_room
        LEFT JOIN LATERAL (SELECT 1 AS yup) AS R1 ON TRUE
        CROSS JOIN LATERAL (SELECT 2 AS nope) AS R2  -- CROSS JOIN LATERAL test
    ORDER BY P.lastname NULLS LAST
    ;

    PERFORM now()
    FROM ext.Persons AS P
        LEFT JOIN Own ON Own.id_person = P.id
        LEFT JOIN Rooms VALUES ON VALUES.id = Own.id_room
    ORDER BY P.lastname
    LIMIT 3 OFFSET 2
    ;
END;
$$;

-- DROP PROCEDURE GetDeptChain;
CREATE PROCEDURE GetDeptChain (p_id int, INOUT res01 refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN res01 FOR
        -- special comment
        /*
            multiline comment
            # 1
            about semantics
        */
    WITH RECURSIVE C AS
        (
            SELECT 5 AS done
        )
        , R AS
        (
            SELECT  id,
                    id_parent,
                    name,
                    C.done AS "order"
            FROM Depts
                CROSS JOIN C
            WHERE id = GetDeptChain.id

            UNION ALL

            SELECT  D.id,
                    D.id_parent,
                    D.name,
                    R."order" + 1
            FROM R
                     INNER JOIN Depts AS D ON D.id = R.id_parent
        )
    SELECT  id,
            name,
            p_id as float,
            EXTRACT(hour FROM some_date)
    FROM R
    HAVING EXTRACT(hour FROM some_date) is not null     -- test (a) HAVING, (b) EXTRACT, (c) IS NOT NULL
    ORDER BY R.order;

    SELECT name,
           'literal ''''' literal
    FROM shifts, unions u;      -- join through comma
END;
$$;

-- DROP PROCEDURE ext.Calc;
CREATE PROCEDURE ext.Calc ()
LANGUAGE plpgsql
AS $$
    DECLARE
        dt date;
        over int := 9;
        "g h" real;
        bwahaha int[];
    BEGIN
        dt := now();
        --SELECT 6 as done;
        --SELECT 't' as over;
    END;
$$;

CREATE FUNCTION ext.Sum (a money, b money)
RETURNS decimal
AS $$
    BEGIN
        RETURN a + b;
    END
$$ LANGUAGE plpgsql;

CREATE FUNCTION :owner.Sum (a money, b money)
    RETURNS bigint
AS $$
    BEGIN
        RETURN (a + b * 1.3)::decimal::bigint;
    END
$$ LANGUAGE plpgsql;

-- Overloads that a named-argument call has to tell apart. Each pair agrees on
-- everything a call site could use except the declared parameters themselves, so a call
-- that binds its arguments by name and not by position resolves to the one the
-- catalogue does not order last -- which is what the fallback would otherwise answer.

-- The same two names in the two orders. A call naming them out of order still names
-- these parameters, so the types reach resolution in declared order or not at all.
CREATE FUNCTION named_args (a varchar, b int)
    RETURNS date
AS $$ BEGIN RETURN '2020-01-01'::date; END $$ LANGUAGE plpgsql;

CREATE FUNCTION named_args (a int, b varchar)
    RETURNS bigint
AS $$ BEGIN RETURN a; END $$ LANGUAGE plpgsql;

-- Trailing defaults, which is what a named argument is for: naming the third parameter
-- leaves the second to its default rather than shifting it into second position.
CREATE FUNCTION named_skips (a int, b int DEFAULT 2, c varchar DEFAULT 'x')
    RETURNS date
AS $$ BEGIN RETURN '2020-01-01'::date; END $$ LANGUAGE plpgsql;

CREATE FUNCTION named_skips (a bigint, b int DEFAULT 2, c int DEFAULT 3)
    RETURNS bigint
AS $$ BEGIN RETURN a; END $$ LANGUAGE plpgsql;

-- Disjoint parameter names over identical argument types, so nothing but the name can
-- decide: the overload that does not declare the name written at the call site has to be
-- rejected, exactly as PostgreSQL rejects it.
CREATE FUNCTION named_disjoint (p_first int)
    RETURNS date
AS $$ BEGIN RETURN '2020-01-01'::date; END $$ LANGUAGE plpgsql;

CREATE FUNCTION named_disjoint (q_second int)
    RETURNS bigint
AS $$ BEGIN RETURN q_second; END $$ LANGUAGE plpgsql;

-- Two variadic overloads whose ELEMENT types differ, which is the only shape where a
-- variadic position decides anything: the fixed argument is the same int in both, so a
-- call is answered by its elements or by catalogue order and by nothing else.
CREATE FUNCTION variadic_elem (a int, VARIADIC rest varchar[])
    RETURNS date
AS $$ BEGIN RETURN '2020-01-01'::date; END $$ LANGUAGE plpgsql;

CREATE FUNCTION variadic_elem (a int, VARIADIC rest int[])
    RETURNS bigint
AS $$ BEGIN RETURN a; END $$ LANGUAGE plpgsql;

-- DROP PROCEDURE RoomsForPerson;
CREATE PROCEDURE RoomsForPerson (
        id_person uuid,
        INOUT res01 refcursor,
        INOUT res02 refcursor,
        bwahaha int[],
        INOUT get_array int[],
        card_type mapped,
        name varchar(100) = 'none',
        over bool = true,
        dt01 date = null,
        dt02 timestamp = null,
        dt03 interval = null,
        dt04 time = null,
        txt text = null,
        amount money = null,
        INOUT came bigint = 115,
        INOUT done char(5) = 'emp'      -- argument type read as bpchar
        )
LANGUAGE 'plpgsql'
AS $$
    DECLARE
        sample int := 34;       -- try
    BEGIN
        OPEN res01 FOR
        SELECT  id,
                lastname,
                firstname,
                dob,
                tab_num,
                '{5, 8, 2, 0, 1}'::int[] AS them_all,
                ('{5, 8, 2, 0, 1}'::int [/* inside */ ] )[3] AS piece,
                --sample,
                sample::reAL,
                sample + 45 AS "had it",
                Persons.status,
                CAST(2 as varchar(10)) || '&?' AS redirect,
                CAST('5' || '7' as int) AS compound
        FROM ext.Persons
        WHERE id = id_person
        ;

        UPDATE ext.Persons
        SET effect = effect + 1
        WHERE id = id_person
        ;

        /*
            second resultset
        */
        OPEN res02 FOR
        SELECT  R.*,
                '{ 1, 5, 8 }'::int[] AS ord,
                '{"T":"done"}'::json as json
        FROM Own O
            INNER JOIN Rooms AS R ON R.id = O.id_room
        WHERE O.id_person = RoomsForPerson.id_person
        ;

        sample := sample + 1;
        came := 31 + sample;
        done := came::varchar;
        get_array := '{5, 8, 2, 0, 1}'::int[];
    END;
$$;

-- DROP PROCEDURE ext.Empty;
CREATE PROCEDURE ext.Empty ()
LANGUAGE plpgsql
AS $$
    BEGIN
    END;
$$;

-- DROP PROCEDURE get_single_row;
CREATE PROCEDURE get_single_row (INOUT partial refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN partial FOR
            -- # 1
    SELECT  id,
            name,
            name as float
    FROM Rooms;
END;
$$;

-- DROP PROCEDURE get_scalar;
CREATE PROCEDURE get_scalar (INOUT partial refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN partial FOR
            -- # 1
    SELECT  name
    FROM Rooms R
    ORDER BY R.name;
END;
$$;

-- DROP PROCEDURE get_user_and_details;
CREATE PROCEDURE get_user_and_details (INOUT "user" refcursor, INOUT details refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN "user" FOR
            -- # 1
    SELECT  name
    FROM Rooms R;

    OPEN details FOR
    SELECT
        id,
        lastname,
        firstname,
        dob,
        tab_num,
        effect
    FROM ext.Persons;
END;
$$;

-- DROP PROCEDURE get_array;
CREATE PROCEDURE get_array (INOUT names refcursor, INOUT by_person refcursor, INOUT "grouping_sets" refcursor, INOUT "rollup" refcursor, INOUT "cube" refcursor, INOUT "unnest" refcursor, INOUT "unnest_alias_cols" refcursor, INOUT "generate_series" refcursor,
    INOUT second refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN names FOR
    SELECT  extents,
            --array[null, null, true, false],   -- nulls in arrays don't come through
            array[true, false],
            array(with r as (select name from Depts) select distinct * from r) as names,
            '{5, 8, 2}'::int[] "order",
            enum_range(NULL::app_status),
            array[7, 3, 1]||12 array_plus_item,
            array[7, 3, 1] || array[4, 0] array_plus_array,
            12||array[7, 3, 1] item_plus_array
    FROM Rooms;

    OPEN by_person FOR
    SELECT  id_person,
            array_agg(id_room),
            array_agg(DISTINCT id_room) AS w1,
            array_agg(id_room ORDER BY id_room DESC) FILTER (WHERE id_room != 8) AS w2,
            -- STRING_AGG: concatenate values with delimiter
            string_agg(id_room::text, ', ') AS str_agg,
            string_agg(id_room::text, '; ' ORDER BY id_room) AS str_agg_ord,
            -- BOOL_AND/BOOL_OR/EVERY: boolean aggregates
            bool_and(id_room > 0) AS bool_and_test,
            bool_or(id_room > 5) AS bool_or_test,
            every(id_room > 0) AS every_test,
            -- JSON_AGG/JSONB_AGG: aggregate into JSON array
            json_agg(id_room) AS json_agg_test,
            jsonb_agg(id_room) AS jsonb_agg_test,
            json_agg(id_room ORDER BY id_room DESC) AS json_agg_ord,
            jsonb_agg(jsonb_build_object('room', id_room, 'person', id_person) ORDER BY id_room) FILTER (WHERE id_room != 8) AS jsonb_agg_ord,
            -- JSON_OBJECT_AGG/JSONB_OBJECT_AGG: aggregate key/value into JSON object
            json_object_agg(id_room, id_person) AS json_obj_agg_test,
            jsonb_object_agg(id_room, id_person) AS jsonb_obj_agg_test,
            -- TO_JSON/TO_JSONB/ROW_TO_JSON: convert values to JSON
            to_json(id_person) AS to_json_test,
            to_jsonb(id_person) AS to_jsonb_test,
            row_to_json(Own) AS row_to_json_test,
            -- CONCAT_WS: concatenate with separator
            concat_ws(', ', id_person::text, id_room::text) AS concat_ws_test,
            -- PERCENTILE_CONT/PERCENTILE_DISC: ordered-set aggregates with WITHIN GROUP
            percentile_cont(0.5) WITHIN GROUP (ORDER BY id_room) AS percentile_cont_test,
            percentile_disc(0.5) WITHIN GROUP (ORDER BY id_room) AS percentile_disc_test,
            -- MODE: most frequent value with WITHIN GROUP
            mode() WITHIN GROUP (ORDER BY id_room) AS mode_test
    FROM Own
    GROUP BY id_person;

    -- GROUPING SETS: multiple grouping combinations
    OPEN "grouping_sets" FOR
    SELECT id_person, id_room, count(*) AS cnt
    FROM Own
    GROUP BY GROUPING SETS ((id_person, id_room), (id_person), ());

    -- ROLLUP: hierarchical subtotals
    OPEN "rollup" FOR
    SELECT id_person, id_room, count(*) AS cnt
    FROM Own
    GROUP BY ROLLUP (id_person, id_room);

    -- CUBE: all grouping combinations
    OPEN "cube" FOR
    SELECT id_person, id_room, count(*) AS cnt
    FROM Own
    GROUP BY CUBE (id_person, id_room);

    OPEN "unnest" FOR
    SELECT  unnest(array[2, 4, 9]),      -- unnamed (goes 'unnest'), converted to rows
            unnest(array[7, 11]) AS e,   -- named ('e'), converted to rows
            W,  -- simple name
            W.W AS QW   -- self-qualified name
    FROM unnest(array['X', 'Y']) W
    ;

    -- Test table alias with column names: AS alias(col1, col2, ...)
    OPEN "unnest_alias_cols" FOR
    SELECT d, d.day_id FROM UNNEST(ARRAY[1, 2, 3]) AS d(day_id)
    ;

    OPEN "generate_series" FOR
    SELECT  generate_series('2008-03-01 00:00'::timestamp,
                              '2008-03-04 12:00', '10 hours'); -- unnamed (goes 'generate_series'), converted to rows

    OPEN second FOR
    SELECT  *
    FROM generate_series(1, 10)
        LEFT JOIN generate_series(31, 40) AS W ON true;
END;
$$;

-- DROP PROCEDURE get_join_single;
CREATE PROCEDURE get_join_single (INOUT "joined" refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN "joined" FOR
    SELECT  DISTINCT ON (documents.id) *
    FROM    (
            VALUES
            (1, 'Test Title'),
            (2, 'Test Title 2')
            ) documents (id, title)
    JOIN    (
            VALUES
            (1, 1, '2006-01-01'::DATE),
            (2, 1, '2007-01-01'::DATE),
            (3, 1, '2008-01-01'::DATE),
            (4, 2, '2009-01-01'::DATE),
            (5, 2, '2010-01-01'::DATE)
            ) updates (id, document_id, date)
    ON      updates.document_id = documents.id
    ORDER BY
            documents.id, updates.date DESC;

    -- insert, returning nothing
    INSERT INTO Own (id_person, id_room)
    SELECT  P.id,
            R.id
    FROM ext.Persons AS P
        CROSS JOIN Rooms AS R
    WHERE P.lastname = 'Pevshitz'
        AND R.name = 'HR'
    ;
END;
$$;

-- DROP PROCEDURE get_inserted;
CREATE PROCEDURE get_inserted (INOUT inserted refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN inserted FOR
    INSERT INTO Own (id_person, id_room)
    SELECT  P.id,
            R.id
    FROM ext.Persons AS P
        CROSS JOIN Rooms AS R
    WHERE P.lastname = 'Pevshitz'
        AND R.name = 'HR'
    RETURNING *
    ;
END;
$$;

-- DROP PROCEDURE get_value_types;
CREATE PROCEDURE get_value_types
(
    INOUT result refcursor,
    INOUT expressions_2 refcursor,
    INOUT nulls refcursor/*,
    INOUT nulled_arrays refcursor*/
)
LANGUAGE 'plpgsql'
AS $$
DECLARE
    owner_sum bigint;
BEGIN
    owner_sum := Sum (100::money, 200::money);

    OPEN result FOR
    -- # 1
    SELECT  2 as int,
            1.5 as numeric,
            1e-3 as numeric_e_neg,
            1.26e+3 as numeric_e_pos,
            1.26e2 as numeric_e_def,
            .238::real as real,
            4.::float as float,
            .238::money as money,
            'n'::character varying as varchar,
            'name'::char(5) given,
            '1983-06-01'::timestamp without time zone remote,
            false as bool,
            pg_typeof(5) regtype,
            'hold'::app_status as last_status,
            array['enclosed', 'sealed']::no_proc.package[] packages,
            owner_sum,
            'Debit'::mapped AS card_type,
            'open'::no_proc.package AS full_qual,
            'sealed'::"no_proc"."package" AS full_qual_quot,
            'enclosed'::"no_proc".package AS full_qual_quot_2
        ;

    OPEN expressions_2 FOR
    -- # 1
    SELECT  noW() + interval '10 days'+interval'2d' as timestamptz,
            ext.SUM(3::money, 2::money) as money,
            '2020-03-01'::date + '14:50'::interval AS "timestamp 2",
            '2020-03-01'::date + '14:50'::time AS "timestamp 3",
            now() - '2020-03-01'::date AS interval,
            5 > 4 AS bool,
            5 <= 2*3 AnD NOT 4.5 isnull AS "bool 2",
            EXISTS (SELECT 1 FROM Rooms WHERE id = 12) "bool 3",
            'x' || 'y' "varchar 1",
            'x_'||true "varchar 2",
            false||'_y' "varchar 3",
            800 - (select 50::money * 6.1)::numeric::bigint AS bigint,
            5 * 1 betWEEN 1 and 6 + 2 AS "betWEEN 2",
            'ABC'::bytea loop,
            50::money * 6.1 AS "money 2",
            (with rooms as (select id::bigint as name from rooms order by id) select array_agg(name) from rooms)[2],     -- array_agg bigint
            (select array_agg(name) from rooms)[2] array_agg_2,     -- array_agg_2 varchar
            CASE WHEN 6 * ( 2 + 3 ) betWEEN 1 and 6 THEN 'test' WHEN 6 > 5 THEN 'done' ELSE 'none' END,  -- "case" varchar
            'test' ~*   'e' AS r1,
            'test' ~    'e' AS r2,
            'test' !~*  'e' AS r3,
            'test' !~   'e' AS r4,
            'test' ~~*  'e' AS r5,
            'test' ~~   'e' AS r6,
            'test' !~~* 'e' AS r7,
            'test' !~~  'e' AS r8,
            ARRAY[5, 9] && ARRAY[4, 5] AND 9 > 5 AS array_overlap
        ;

    OPEN nulls FOR
    -- # 1
    SELECT  null::int as int,
            null::numeric as numeric,
            null::float as float,
            null::real as real,
            null::bigint as bigint,
            null::smallint as smallint,
            null::money as money,
            null::varchar as varchar,
            null::uuid as uuid,
            null::timestamp without time zone as timestamp,
            null::date as date,
            null::bool as bool,
            null::mapped AS card_type,
            coalesce(true, false) AS coalesce_first,
            coalesce(null, 1e-2) AS coalesce_second,
            GREATEST(1, 2, 3) AS greatest_int,
            LEAST(1, 2, 3) AS least_int,
            GREATEST('a'::text, 'b', 'c') AS greatest_text,
            LEAST(1.5, 2.5) AS least_numeric,
            -- NULLIF(a, b): returns NULL if a = b, otherwise returns a
            NULLIF(1, 0) AS nullif_int,
            NULLIF('test'::text, '') AS nullif_text
        ;

    /*
    -- nulls in arrays don't come through
    OPEN nulled_arrays FOR
    SELECT  array[null, 2, 9] as int,
            array[null, 2.5] as numeric,
            array[null, 2.5::float] as float,
            array[null, '7702f204a409546693f71875b263e804'::uuid] as uuid,
            array[null, true, false] as bool
        ;
    */
END;
$$;

-- DROP PROCEDURE get_numeric_types_math;
CREATE PROCEDURE get_numeric_types_math (INOUT result refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    /*
A=(numeric real float int smallint bigint)
for F in "${A[@]}"; do
    for S in "${A[@]}"; do
        echo "1::$F + 1::$S AS res_""$F""_$S,"
    done
done

for F in "${A[@]}"; do
    for S in "${A[@]}"; do
        echo "res_""$F""_$S,"
        echo "pg_typeof(res_""$F""_$S) AS type_""$F""_$S,"
    done
done
    */
    OPEN result FOR
        -- # 1
    WITH R AS
    (
        SELECT
          1::numeric + 1::numeric AS res_numeric_numeric,
          1::numeric + 1::real AS res_numeric_real,
          1::numeric + 1::float AS res_numeric_float,
          1::numeric + 1::int AS res_numeric_int,
          1::numeric + 1::smallint AS res_numeric_smallint,
          1::numeric + 1::bigint AS res_numeric_bigint,
          1::real + 1::numeric AS res_real_numeric,
          1::real + 1::real AS res_real_real,
          1::real + 1::float AS res_real_float,
          1::real + 1::int AS res_real_int,
          1::real + 1::smallint AS res_real_smallint,
          1::real + 1::bigint AS res_real_bigint,
          1::float + 1::numeric AS res_float_numeric,
          1::float + 1::real AS res_float_real,
          1::float + 1::float AS res_float_float,
          1::float + 1::int AS res_float_int,
          1::float + 1::smallint AS res_float_smallint,
          1::float + 1::bigint AS res_float_bigint,
          1::int + 1::numeric AS res_int_numeric,
          1::int + 1::real AS res_int_real,
          1::int + 1::float AS res_int_float,
          1::int + 1::int AS res_int_int,
          1::int + 1::smallint AS res_int_smallint,
          1::int + 1::bigint AS res_int_bigint,
          1::smallint + 1::numeric AS res_smallint_numeric,
          1::smallint + 1::real AS res_smallint_real,
          1::smallint + 1::float AS res_smallint_float,
          1::smallint + 1::int AS res_smallint_int,
          1::smallint + 1::smallint AS res_smallint_smallint,
          1::smallint + 1::bigint AS res_smallint_bigint,
          1::bigint + 1::numeric AS res_bigint_numeric,
          1::bigint + 1::real AS res_bigint_real,
          1::bigint + 1::float AS res_bigint_float,
          1::bigint + 1::int AS res_bigint_int,
          1::bigint + 1::smallint AS res_bigint_smallint,
          1::bigint + 1::bigint AS res_bigint_bigint
    )
        SELECT
          res_numeric_numeric,
          pg_typeof(res_numeric_numeric)::varchar(30) AS type_numeric_numeric,
          res_numeric_real,
          pg_typeof(res_numeric_real)::varchar(30) AS type_numeric_real,
          res_numeric_float,
          pg_typeof(res_numeric_float)::varchar(30) AS type_numeric_float,
          res_numeric_int,
          pg_typeof(res_numeric_int)::varchar(30) AS type_numeric_int,
          res_numeric_smallint,
          pg_typeof(res_numeric_smallint)::varchar(30) AS type_numeric_smallint,
          res_numeric_bigint,
          pg_typeof(res_numeric_bigint)::varchar(30) AS type_numeric_bigint,
          res_real_numeric,
          pg_typeof(res_real_numeric)::varchar(30) AS type_real_numeric,
          res_real_real,
          pg_typeof(res_real_real)::varchar(30) AS type_real_real,
          res_real_float,
          pg_typeof(res_real_float)::varchar(30) AS type_real_float,
          res_real_int,
          pg_typeof(res_real_int)::varchar(30) AS type_real_int,
          res_real_smallint,
          pg_typeof(res_real_smallint)::varchar(30) AS type_real_smallint,
          res_real_bigint,
          pg_typeof(res_real_bigint)::varchar(30) AS type_real_bigint,
          res_float_numeric,
          pg_typeof(res_float_numeric)::varchar(30) AS type_float_numeric,
          res_float_real,
          pg_typeof(res_float_real)::varchar(30) AS type_float_real,
          res_float_float,
          pg_typeof(res_float_float)::varchar(30) AS type_float_float,
          res_float_int,
          pg_typeof(res_float_int)::varchar(30) AS type_float_int,
          res_float_smallint,
          pg_typeof(res_float_smallint)::varchar(30) AS type_float_smallint,
          res_float_bigint,
          pg_typeof(res_float_bigint)::varchar(30) AS type_float_bigint,
          res_int_numeric,
          pg_typeof(res_int_numeric)::varchar(30) AS type_int_numeric,
          res_int_real,
          pg_typeof(res_int_real)::varchar(30) AS type_int_real,
          res_int_float,
          pg_typeof(res_int_float)::varchar(30) AS type_int_float,
          res_int_int,
          pg_typeof(res_int_int)::varchar(30) AS type_int_int,
          res_int_smallint,
          pg_typeof(res_int_smallint)::varchar(30) AS type_int_smallint,
          res_int_bigint,
          pg_typeof(res_int_bigint)::varchar(30) AS type_int_bigint,
          res_smallint_numeric,
          pg_typeof(res_smallint_numeric)::varchar(30) AS type_smallint_numeric,
          res_smallint_real,
          pg_typeof(res_smallint_real)::varchar(30) AS type_smallint_real,
          res_smallint_float,
          pg_typeof(res_smallint_float)::varchar(30) AS type_smallint_float,
          res_smallint_int,
          pg_typeof(res_smallint_int)::varchar(30) AS type_smallint_int,
          res_smallint_smallint,
          pg_typeof(res_smallint_smallint)::varchar(30) AS type_smallint_smallint,
          res_smallint_bigint,
          pg_typeof(res_smallint_bigint)::varchar(30) AS type_smallint_bigint,
          res_bigint_numeric,
          pg_typeof(res_bigint_numeric)::varchar(30) AS type_bigint_numeric,
          res_bigint_real,
          pg_typeof(res_bigint_real)::varchar(30) AS type_bigint_real,
          res_bigint_float,
          pg_typeof(res_bigint_float)::varchar(30) AS type_bigint_float,
          res_bigint_int,
          pg_typeof(res_bigint_int)::varchar(30) AS type_bigint_int,
          res_bigint_smallint,
          pg_typeof(res_bigint_smallint)::varchar(30) AS type_bigint_smallint,
          res_bigint_bigint,
          pg_typeof(res_bigint_bigint)::varchar(30) AS type_bigint_bigint
        FROM R
    ;
END;
$$;

-- DROP PROCEDURE get_operators;
CREATE PROCEDURE get_operators (INOUT result refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN result FOR
    -- # 1
    SELECT  5 > all(array[2, 1, 4]) AS t1,
            10 > any(select id from rooms) as t2,
            10 > some(select id from rooms) as t4,
            2 IN (select id from rooms) as t3,
            - 5 - - - - 11 sum,  -- no 'as', and unary minuses
            (5 > 3) IS TRUE AS istrue_test,
            (5 < 3) IS NOT TRUE AS isnottrue_test,
            -- IS [NOT] DISTINCT FROM: null-safe (in)equality
            (5 IS DISTINCT FROM 3) AS isdistinct_test,
            (5 IS NOT DISTINCT FROM 5) AS isnotdistinct_test,
            -- AT TIME ZONE. Its result type comes from the LEFT operand
            -- alone, and the three documented rows are NOT a symmetric flip:
            -- timestamptz drops its zone, timestamp gains one, but timetz KEEPS its
            -- own. The to_char case is the shape that motivated the work -- an
            -- ORDER BY key wrapped in a function call.
            now () AT TIME ZONE 'UTC' AS attz_drops_zone,
            '2020-03-01 14:50'::timestamp AT TIME ZONE 'UTC' AS attz_adds_zone,
            '14:50'::timetz AT TIME ZONE 'UTC' AS attz_timetz_keeps_zone,
            '14:50'::time AT TIME ZONE 'UTC' AS attz_time_gains_zone,
            to_char (now () AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS') AS attz_in_call,
            -- COLLATE. A postfix that decides how values COMPARE and never what type
            -- they are, so each of these keeps the type of its left operand. The name is
            -- parsed and dropped -- quoted, unquoted and schema-qualified alike -- and
            -- the array_agg ORDER BY is the shape that motivated the work.
            'b' COLLATE "C" AS collate_keeps_type,
            'B'::varchar COLLATE pg_catalog."C" AS collate_qualified_name,
            to_char (now (), 'YYYY') COLLATE "C" AS collate_on_call_result,
            'b' COLLATE ucs_basic AS collate_unquoted_name,
            length ('b' COLLATE "C") AS collate_in_call,
            (
                SELECT array_agg (rooms.name ORDER BY lower (rooms.name) COLLATE "C")
                FROM rooms
            ) AS collate_in_agg_order,
            -- Bitwise XOR. The result is the wider integer operand. '#' opens the JSON
            -- path operators too, so the last row checks that #>> still reads as one
            -- operator rather than as '#' followed by '>>'. The cast chain is the shape
            -- that motivated the work: a hash salt XORed into an ORDER BY key.
            5 # 3 AS xor_int,
            5::bigint # 3 AS xor_widens,
            ('x' || substr (md5 ('a'), 1, 16))::bit(64)::bigint # 7::bigint AS xor_in_cast_chain,
            '{"a": {"b": 1}}'::jsonb #>> '{a,b}' AS xor_leaves_json_path_alone,
            -- A name several functions share. lower is two of them: lower(text), and
            -- the lower bound of a range, lower(anyrange), whose anyelement return type
            -- is a pseudo-type no wrapper can carry a value of. Resolution has to land on
            -- the candidate that names a real type. Inside an ORDER BY the type is
            -- discarded and either candidate passes, so the case has to be a column.
            lower ('B'::varchar) AS overloaded_name_resolves_to_a_real_type,
            -- Overloads that all name a real type, differing in what they return.
            -- date_trunc is four of them, and the argument types written at the call
            -- site are the only thing that tells them apart: the same name yields
            -- timestamptz, timestamp and interval here. The nested, three-argument and
            -- subselect rows are the argument shapes resolution has to evaluate --
            -- an argument was never asked for its type before, so each one is a way
            -- for the evaluation itself to fail.
            date_trunc ('day', now ()) AS overload_by_arg_timestamptz,
            date_trunc ('day', '2020-01-01'::timestamp) AS overload_by_arg_timestamp,
            date_trunc ('day', '1 day'::interval) AS overload_by_arg_interval,
            date_trunc ('day', date_trunc ('hour', now ())) AS overload_by_nested_call,
            date_trunc ('day', now (), 'UTC') AS overload_by_arity,
            date_trunc ('day', (SELECT now () FROM rooms LIMIT 1)) AS overload_by_subselect_arg
    -- and where an ORDER BY key carries a direction after it
    ORDER BY now () AT TIME ZONE 'UTC', 'b' COLLATE "C" DESC, 5 # 3
    ;
END;
$$;

CREATE PROCEDURE get_variadic_calls (INOUT result refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN result FOR
    -- # 1
    -- A variadic call in both of its spellings. Expanded, the arguments at and past the
    -- variadic position are ELEMENTS of the array, so each is matched against the element
    -- type; written with VARIADIC, the array is passed whole and is matched against the
    -- array type. Either way the value there constrains the overload -- unscored it would
    -- say nothing, including where it rejects the candidate outright, and the call would
    -- be decided by its fixed arguments alone.
    SELECT  variadic_elem (1, 'x'::varchar, 'y'::varchar) AS variadic_elements_decide,
            variadic_elem (1, VARIADIC array['x'::varchar]) AS variadic_array_passed_whole,
            -- The complement: elements that reject the other candidate instead.
            variadic_elem (1, 2, 3) AS variadic_int_elements
    FROM rooms
    ;
END;
$$;

CREATE PROCEDURE get_named_argument_calls (INOUT result refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN result FOR
    -- # 1
    -- Named arguments. PostgreSQL's own syntax for binding an argument to a declared
    -- parameter instead of to a position, in both spellings: the arrow and the legacy
    -- assignment. Which overload a call means is decided from the types its arguments
    -- carry, so a name has to reach resolution as the parameter it names -- the types
    -- then arrive in declared order however they were written.
    SELECT  named_args (b => 1, a => 'x'::varchar) AS named_out_of_order,
            named_args (b := 1, a := 'x'::varchar) AS named_legacy_spelling,
            -- Positional arguments may precede named ones, and never follow them.
            named_args ('x'::varchar, b => 1) AS named_after_positional,
            -- A named argument leaves the parameters it skipped to their defaults.
            named_skips (1, c => 'y'::varchar) AS named_skips_a_default,
            -- The name alone decides here: both overloads take one int, and only one of
            -- them declares a parameter of this name.
            named_disjoint (p_first => 1) AS named_rejects_unmatched_name
    FROM rooms
    ;
END;
$$;

-- DROP PROCEDURE test_loops;
CREATE PROCEDURE test_loops ()  -- no parameters
LANGUAGE 'plpgsql'
AS $$
DECLARE
    v_empty_array UUID[];
    VoidThings_2 varchar(20);
    fake int;
    t varchar(20);
    i int;
    rec record;
    src refcursor;
BEGIN
    v_empty_array := COALESCE(v_empty_array, ARRAY[]::UUID[]);
    INSERT INTO VoidThings (category, height, stub)
    VALUES ('empty', 2, default);

    INSERT INTO VoidThings
    VALUES ('exhaust', 7, default);

    INSERT INTO VoidThings (category, height)
    VALUES ('guest', 11), ('need', 10), ('empty', 21);

    INSERT INTO VoidThings (category, height)
    SELECT 'need', DATE_PART('month',dob)
    FROM ext.Persons
    WHERE not dob is null;

    VoidThings_2 := 'dreams';
    SELECT 'guest' AS cat, DATE_PART('month',dob) * 2 + 1 AS height
    INTO VoidThings_2       -- here: what var goes here?
    FROM ext.Persons
    WHERE not dob is null;

    DELETE FROM Own
    WHERE id_person = '4ef2fcf9-8f5b-41c3-8127-1a1c464bb10a';

    -- DELETE with USING clause (PostgreSQL-specific join syntax for DELETE)
    DELETE FROM VoidThings v
    USING ext.Persons p
    WHERE v.category = p.name
    AND p.effect > 0;

    -- = ANY(array) comparison syntax
    DELETE FROM VoidThings v
    USING ext.Persons p
    WHERE v.category = p.name
    AND p.id = ANY(v_empty_array);

    /*
    SELECT 'guest' AS cat, DATE_PART('month',dob) * 2 + 1 AS height
    INTO TEMP VoidThings_3
    FROM ext.Persons
    WHERE not dob is null;
    */

    UPDATE ext.Persons
    SET effect = effect + 1
    WHERE id = '731B7BD8-AEEA-4A67-80C7-3A9E666F1FDA'
    ;

    FOR t IN SELECT * FROM json_array_elements_text('["barber", "plumber"]')
    LOOP
        FOR i IN 45..54 BY 3
        LOOP
            INSERT INTO VoidThings (category, height)
            VALUES (t, i);
        END LOOP;

        FOR i IN REVERSE 81..78
        LOOP
            INSERT INTO VoidThings (category, height)
            VALUES (t || '_rev', i);
        END LOOP;
    END LOOP;

    FOREACH i IN ARRAY array[21, 22, 23, 24]
    LOOP
        CASE WHEN i <= 23
                AND 'name' IN ('row', 'name', 'index')      -- test for 'in row'
            THEN
                INSERT INTO VoidThings (category, height)
                VALUES ('foreach-case', i);
            WHEN i BETWEEN 23 AND 24 THEN
                INSERT INTO VoidThings (category, height)
                VALUES ('foreach-case-bw', i);
        END CASE;

        IF i <= 23 THEN
            INSERT INTO VoidThings (category, height)
            VALUES ('foreach-if', i);
        ELSIF i = 24 THEN
            INSERT INTO VoidThings (category, height)
            VALUES ('foreach-elsif', i);
        ELSE
            INSERT INTO VoidThings (category, height)
            VALUES ('foreach-else', i);
        END IF;
    END LOOP;

    i := 1;
    WHILE i < 3
    LOOP
        i := i + 1;
        INSERT INTO VoidThings (category, height)
        VALUES ('trust', i * 11 + 6);
    END LOOP;

    FETCH LAST FROM src INTO rec;

    -- An argument the surrounding context cannot type. A record variable's field is not
    -- a name the analyzer carries, and resolving an overloaded name now asks every
    -- argument what type it is -- so this is the shape where the asking itself fails.
    -- Such an argument constrains nothing and the name answers on its own; it must not
    -- take the procedure down with it.
    t := lower (rec.category);

    /*
    FETCH FORWARD FROM src INTO rec;
    FETCH FORWARD 1 FROM src INTO rec;
    FETCH FORWARD 1+1 FROM src INTO rec;
    FETCH FORWARD ALL FROM src INTO rec;
    FETCH ALL FROM src INTO rec;
    */
END;
$$;

-- DROP PROCEDURE get_returning;
CREATE PROCEDURE get_returning
(
    INOUT insert_result_1 refcursor,
    INOUT insert_result_2 refcursor,
    INOUT delete_result_1 refcursor,
    INOUT update_result_1 refcursor
)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    -- insert values
    OPEN insert_result_1 FOR
    INSERT INTO VoidThings (category, height)
    VALUES ('guest', 16), ('need', 22), ('empty', 36)
    RETURNING height AS notch, category
    ;

    -- insert select
    OPEN insert_result_2 FOR
    INSERT INTO VoidThings (category, height)
    SELECT 'need', DATE_PART('month',dob)
    FROM ext.Persons
    WHERE not dob is null
    RETURNING *
    ;

    OPEN delete_result_1 FOR
    DELETE FROM Own
    WHERE id_person = '4ef2fcf9-8f5b-41c3-8127-1a1c464bb10a'
    RETURNING *
    ;

    OPEN update_result_1 FOR
    UPDATE Own
    SET id_person = '4ef2fcf9-8f5b-41c3-8127-1a1c464bb10a'
    WHERE id_person = '4ef2fcf9-8f5b-41c3-8127-1a1c464bb10a'
    RETURNING 1 AS ok_done, *
    ;
END;
$$;

-- DROP PROCEDURE get_dml_cte_columns;
-- A data-modifying CTE is a SOURCE, not just a statement that runs first: its RETURNING
-- list is the CTE's column list, and the query around it may select those columns, alias
-- them, aggregate over them and join them. Resolving the body but discarding its shape
-- lets the statement parse and then fails every reference to it.
CREATE PROCEDURE get_dml_cte_columns
(
    INOUT deleted_rows refcursor,
    INOUT deleted_agg refcursor,
    INOUT inserted_rows refcursor,
    INOUT updated_rows refcursor,
    INOUT joined_rows refcursor,
    INOUT no_returning refcursor
)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    -- DELETE ... RETURNING, columns selected by qualified name
    OPEN deleted_rows FOR
    WITH d AS
    (
        DELETE FROM Rooms
        WHERE Rooms.id = 1
        RETURNING Rooms.id, Rooms.name
    )
    SELECT d.id AS gone_id, d.name AS gone_name
    FROM d
    ;

    -- and aggregated over, which is what a caller counting its own effect writes
    OPEN deleted_agg FOR
    WITH d AS
    (
        DELETE FROM Rooms
        WHERE Rooms.id = 2
        RETURNING Rooms.id, Rooms.name, Rooms.extents
    )
    SELECT COUNT (*)::int AS affected_count,
           MIN (d.name) AS any_name,
           MAX (d.id) AS max_id
    FROM d
    ;

    -- INSERT ... RETURNING, with an alias in the RETURNING list
    OPEN inserted_rows FOR
    WITH i AS
    (
        INSERT INTO VoidThings (category, height)
        VALUES ('cte', 7)
        RETURNING id AS new_id, height
    )
    SELECT i.new_id, i.height
    FROM i
    ;

    -- UPDATE ... RETURNING *, so the CTE's columns come from the table
    OPEN updated_rows FOR
    WITH u AS
    (
        UPDATE VoidThings
        SET height = 8
        WHERE VoidThings.category = 'cte'
        RETURNING *
    )
    SELECT u.id, u.category, u.height
    FROM u
    ;

    -- the CTE joined to an ordinary table, so its columns have to reach the same
    -- resolution the table's do
    OPEN joined_rows FOR
    WITH d AS
    (
        DELETE FROM Own
        WHERE Own.id_room = 3
        RETURNING Own.id_person, Own.id_room
    )
    SELECT d.id_person, Rooms.name
    FROM d
    INNER JOIN Rooms ON Rooms.id = d.id_room
    ;

    -- a data-modifying CTE with NO returning clause contributes no columns, and the
    -- query around it may still count its rows
    OPEN no_returning FOR
    WITH d AS
    (
        DELETE FROM Rooms
        WHERE Rooms.id = 4
    )
    SELECT COUNT (*)::int AS ignored
    FROM Rooms
    ;
END;
$$;

-- DROP PROCEDURE insert_conflict;
CREATE PROCEDURE insert_conflict ()
LANGUAGE 'plpgsql'
AS $$
DECLARE
       v_id int;
       v_lastname varchar(50);
BEGIN
    TRUNCATE TABLE Rooms;

    INSERT INTO Rooms
    VALUES (15, 'Yukon')
    ON CONFLICT DO NOTHING
    ;

    INSERT INTO ext.Persons (id, lastname, firstname, dob, tab_num)
    VALUES ('8261e6b17b5f07c3bf1925ee434ebcd9', 'Bodoia', 'Mario', '1978-01-09', 1091)
    ON CONFLICT (id) DO UPDATE
    SET effect = ext.Persons.effect + 1
    ;

    -- multiple
    INSERT INTO ext.Persons (id, lastname, firstname, dob, tab_num)
    VALUES ('8261e6b17b5f07c3bf1925ee434ebcd9', 'Bodoia', 'Mario', '1978-01-09', 1091)
    ON CONFLICT (id, lastname) DO UPDATE
    SET effect = ext.Persons.effect + 1
    ;

    INSERT INTO ext.Persons (id, lastname, firstname, dob, tab_num)
    VALUES ('8261e6b17b5f07c3bf1925ee434ebcd9', 'Bodoia', 'Mario', '1978-01-09', 1091)
    ON CONFLICT (id) DO UPDATE
    SET effect = ext.Persons.effect + 1
    RETURNING id, lastname INTO v_id, v_lastname
    ;

    -- ON CONFLICT with WHERE clause on conflict target (index predicate)
    INSERT INTO ext.Persons (id, lastname, firstname, dob, tab_num)
    VALUES ('8261e6b17b5f07c3bf1925ee434ebcd9', 'Bodoia', 'Mario', '1978-01-09', 1091)
    ON CONFLICT (id) WHERE ext.Persons.tab_num > 0 DO UPDATE
    SET effect = ext.Persons.effect + 1
    ;

    -- ON CONFLICT with WHERE on target + DO NOTHING
    INSERT INTO Rooms (id, name)
    VALUES (15, 'Yukon')
    ON CONFLICT (id) WHERE Rooms.name IS NOT NULL DO NOTHING
    ;

    -- CTE with data-modifying statement (INSERT) inside CTE body
    WITH new_row AS (
        INSERT INTO Rooms (id, name)
        VALUES (99, 'CTE Room')
        RETURNING id, name
    )
    INSERT INTO Rooms (id, name)
    SELECT new_row.id + 1000, new_row.name
    FROM new_row
    ;

    -- CTE with UPDATE inside CTE body
    WITH updated AS (
        UPDATE Rooms SET name = 'Updated'
        WHERE Rooms.id = 99
        RETURNING Rooms.id
    )
    DELETE FROM ext.Persons
    WHERE ext.Persons.tab_num IN (SELECT updated.id FROM updated)
    ;

    -- SELECT ... FOR UPDATE SKIP LOCKED — row-level locking, skipping rows already locked
    SELECT id INTO v_id
    FROM ext.Persons
    WHERE tab_num > 0
    FOR UPDATE SKIP LOCKED
    ;
END;
$$;

-- DROP PROCEDURE get_aggregates;
CREATE PROCEDURE get_aggregates
(
    coef real,
    INOUT result refcursor,
    INOUT ag_sum refcursor,
    INOUT ag_avg refcursor
)
LANGUAGE 'plpgsql'
AS $$
DECLARE
    N int := 1;
    A int := 1;
    B int := 1;
BEGIN
    -- insert values
    OPEN result FOR
    WITH C AS
    (
        SELECT  id_person AS id_agent,
                input,
                date::date,
                'use ''quotes''' "use ""quotes"" """""
        FROM
          ( VALUES
              ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 59, '2020-09-03'),
              ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 40, '2021-07-06'),
              ('A581E1EB-24DF-4C31-A428-14857EC29E7D', 20, '2022-05-09'),
              ('A581E1EB-24DF-4C31-A428-14857EC29E7D', 54, '2020-03-12'),
              ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 36, '2021-01-15')
          ) transactions (id_person, input, date)

        UNION ALL

        SELECT  *
        FROM
        ( VALUES
            ('9CF9848C-E056-4E58-895F-B7C428B81FBA', 61, '2022-02-18'::date, 't1'),
            ('A581E1EB-24DF-4C31-A428-14857EC29E7D', 28, '2020-04-21'::date, 't2')
        ) t2

        UNION

        SELECT '731B7BD8-AEEA-4A67-80C7-3A9E666F1FDA', 32, '2021-10-24'::date, 't3'
    ), FILTERED AS
    (
        SELECT *
        FROM C
    )
    SELECT DISTINCT ON (ext.Persons.id)
            FILTERED.id_agent,
            ext.Persons.lastname,
            SUM(FILTERED.input * coef) AS input,
            COUNT(FILTERED.input),
            COUNT(*) AS count_test,
            COUNT(*) OVER() AS over_test,
            -- LAG/LEAD: access values from previous/next rows
            LAG(FILTERED.input) OVER (ORDER BY FILTERED.date) AS lag_test,
            LEAD(FILTERED.input, 1) OVER (ORDER BY FILTERED.date) AS lead_test,
            -- FIRST_VALUE/LAST_VALUE/NTH_VALUE: access specific values in window frame
            FIRST_VALUE(FILTERED.input) OVER (ORDER BY FILTERED.date) AS first_val,
            LAST_VALUE(FILTERED.input) OVER (ORDER BY FILTERED.date) AS last_val,
            NTH_VALUE(FILTERED.input, 2) OVER (ORDER BY FILTERED.date) AS nth_val,
            FIRST.date "first",
            FIRST."use ""quotes"" """"" use_quotes
    FROM ext.Persons
        LEFT JOIN FILTERED ON FILTERED.id_agent::uuid = ext.Persons.id
        LEFT JOIN FILTERED FIRST ON FIRST.id_agent::uuid = ext.Persons.id
    GROUP BY ext.Persons.id, "first", ext.Persons.lastname, FILTERED.id_agent, FIRST."use ""quotes"" """""
    ORDER BY ext.Persons.id
    LIMIT a * b OFFSET N
    ;

    OPEN ag_sum FOR
    SELECT
        sum(v_int) AS sum_int,
        SUM(v_small) AS sum_small,
        sum(v_big) AS sum_big,
        sum(v_numeric) AS sum_numeric,
        sum(v_money) AS sum_money,
        sum(v_real) AS sum_real
    FROM Aggre;

    OPEN ag_avg FOR
    SELECT
        AVG(v_int) AS avg_int,
        AVG(v_small) AS avg_small,
        AVG(v_big) AS avg_big,
        AVG(v_numeric) AS avg_numeric,
        --avg(v_money),
        AVG(v_real) AS avg_real
    FROM Aggre;
END;
$$;

-- DROP PROCEDURE test_from_select;
CREATE PROCEDURE test_from_select
(
    INOUT result refcursor
)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN result FOR
    SELECT  C.lastname,
            C.room,
            CASE WHEN OWN.id_person NOTNULL THEN 'x' END own
    FROM Own
        RIGHT JOIN
        (
            SELECT  P.id id_person,
                    P.lastname,
                    R.id id_room,
                    R.name room
            FROM ext.Persons AS P
                CROSS JOIN Rooms R
        ) C ON C.id_person = Own.id_person
                    AND C.id_room = Own.id_room
    ;
END;
$$;

-- DROP PROCEDURE test_out;
CREATE PROCEDURE test_out
(
    INOUT p_int int,
    INOUT p_int_arr int[],
    INOUT p_bool bool,
    INOUT p_bool_arr bool[],
    INOUT p_date date,
    INOUT p_date_arr date[],
    INOUT p_instant timestamptz,
    INOUT p_instant_arr timestamptz[],
    INOUT p_datetime timestamp,
    INOUT p_datetime_arr timestamp[],
    INOUT p_varchar varchar(3),
    INOUT p_varchar_arr varchar(3)[],
    INOUT p_bytea bytea,
    INOUT p_status app_status,
    INOUT p_valid_statuses app_status[],
    INOUT p_city city_locale,
    INOUT p_enc_pi_payer bytea,
    INOUT result_1 refcursor
)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    p_int := p_int + 1;
    p_int_arr := p_int_arr || array[-4, 61];
    p_bool := not p_bool;
    p_bool_arr := p_bool_arr || false;
    p_date := '2022-04-01'::date;
    p_date_arr := p_date_arr || array[p_date];

    OPEN result_1 FOR
    -- # 1
    SELECT 5 "in";

    p_instant := '2020-06-19'::timestamptz;
    p_instant_arr := p_instant_arr || array[p_instant, '2019-08-10 23:41'::timestamptz];
    p_datetime := '2020-06-19'::timestamp;
    p_datetime_arr := p_datetime_arr || array[p_datetime, '2019-08-10 23:41'::timestamp];
    p_varchar := 'TRY';
    p_varchar_arr := p_varchar_arr || array[null, p_varchar];       -- nulls are okay for string arrays
    p_bytea := p_bytea || '123'::bytea;
    p_status := 'hold';
    p_valid_statuses := p_valid_statuses || 'pending'::app_status;
    p_city := ('Hamilton', 'Ontario')::city_locale;
    p_enc_pi_payer := (SELECT enc_pi_payer FROM sensitive LIMIT 1);

    /*
    -- for INOUT values, nulls in arrays don't come through
    p_int_arr := p_int_arr || array[null, -4];
    p_bool_arr := p_bool_arr || array[null, false];
    p_date_arr := p_date_arr || array[null, p_date];
    p_timestamp_arr := p_timestamp_arr || array[null, p_timestamp];
    */
END;
$$;

-- DROP PROCEDURE get_composite;
CREATE PROCEDURE get_composite
(
    destination city_locale,
    INOUT result refcursor,
    INOUT matched refcursor
)
LANGUAGE 'plpgsql'
AS $$
DECLARE
    arrow Depts%rowtype;
BEGIN
    UPDATE financial_history
    SET diff.paid.id_currency = 3
    WHERE (diff).paid.id_currency = 2
    ;

    SELECT
        5 as id,
        11 as id_parent,
        'Hall (East)' as name
    INTO arrow;     -- here: use in test

    OPEN result FOR
    SELECT  id,
            diff as_block,
            (diff).date,
            (diff).paid,
            (diff).paid.amount,
            2 * (financial_history.diff).paid.amount AS double_amount,      -- test that 'property taker' has higher priority than multiplication
            'hold'::app_status as last_status,
            null::app_status as aux_status,
            ('Montreal', 'Quebec')::city_locale town,
            array[('Vancouver', 'British Columbia')]::city_locale[] locations
    FROM financial_history
    ORDER BY (diff).date DESC
    ;

    OPEN matched FOR
    -- # 1
    SELECT ('Toronto', 'Ontario')::city_locale AS town;
END;
$$;

-- DROP PROCEDURE test_duplicate_open;
CREATE PROCEDURE test_duplicate_open
(
    i int,
    INOUT scalar refcursor,
    INOUT single refcursor
)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    IF i > 10 THEN
        OPEN scalar FOR
        -- # 1
        SELECT 4 AS id;

        OPEN single FOR
        SELECT  4 AS id,
                'name' AS name;
    ELSE
        -- another branch to fulfill the same refcursors

        OPEN scalar FOR
        SELECT 5 AS id;

        OPEN single FOR
        -- # 1
        -- comment from second instance
        SELECT  5 AS id,
                'name' AS name;
    END IF;
END;
$$;

-- DROP PROCEDURE test_exception;
CREATE PROCEDURE test_exception (message varchar(50), retry int)   -- only IN arguments
LANGUAGE 'plpgsql'
AS $$
DECLARE -- test empty declare section
BEGIN
    RAISE NOTICE 'test';
    RAISE DEBUG 'test';
    RAISE EXCEPTION '%', message;
    RAISE 'test';
    RAISE NOTICE 'after';
    raise exception using errcode = 50001;
END;
$$;

-- DROP PROCEDURE test_get_diagnostics;
-- https://www.postgresql.org/docs/current/plpgsql-statements.html#PLPGSQL-STATEMENTS-DIAGNOSTICS
-- GET [ CURRENT ] DIAGNOSTICS variable { = | := } item [ , ... ];
-- GET STACKED DIAGNOSTICS variable { = | := } item [ , ... ];
CREATE PROCEDURE test_get_diagnostics ()
LANGUAGE 'plpgsql'
AS $$
DECLARE
    rows_affected bigint;
    ctx text;
    state text;
BEGIN
    UPDATE Rooms SET name = name WHERE 1 = 0;
    GET DIAGNOSTICS rows_affected = ROW_COUNT;             -- basic with =
    GET DIAGNOSTICS rows_affected := ROW_COUNT;            -- assignment with :=
    GET CURRENT DIAGNOSTICS rows_affected = ROW_COUNT;     -- with optional CURRENT
    GET DIAGNOSTICS rows_affected = ROW_COUNT, ctx = PG_CONTEXT;   -- multiple items

    BEGIN
        RAISE EXCEPTION 'test';
    EXCEPTION WHEN OTHERS THEN
        GET STACKED DIAGNOSTICS state = RETURNED_SQLSTATE;   -- stacked, in exception handler
    END;
END;
$$;

-- DROP PROCEDURE test_write_encrypted;
CREATE PROCEDURE test_write_encrypted (p_hash bytea, p_enc_pi_payer bytea)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    INSERT INTO sensitive (hash, enc_pi_payer)
    VALUES (p_hash, p_enc_pi_payer);
END;
$$;

-- DROP PROCEDURE test_read_encrypted;
CREATE PROCEDURE test_read_encrypted (INOUT sample refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN sample FOR
    -- # 1
    SELECT  id,
            hash,
            enc_pi_payer
    FROM sensitive
    LIMIT 1
    ;
END;
$$;

-- DROP PROCEDURE test_json;
CREATE PROCEDURE test_json (data json, data_b jsonb, INOUT sample refcursor)    -- taking json or jsonb as arguments
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN sample FOR
    -- # 1
    SELECT  (data->>'t')::int * 2 + (data_b->>'t')::int AS result
    ;
END;
$$;

-- DROP PROCEDURE test_temp_table;
CREATE PROCEDURE test_temp_table (INOUT sample refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    CREATE TEMP TABLE Artists AS
    SELECT  id::varchar(40),
            lastname,
            true AS is_artist,
            now ()
    FROM Persons;

    CREATE TEMP TABLE Drain ON   COMMIT   DROP   AS
    SELECT  id::varchar(40),
            lastname,
            true AS is_artist,
            now ()
    FROM Persons;

    CREATE TEMP TABLE Plain ON   COMMIT  delete  ROWS   AS
    SELECT  id::varchar(40),
            lastname,
            true AS is_artist,
            now ()
    FROM Persons;

    OPEN sample FOR
    SELECT  *
    FROM Artists
    ;
END;
$$;

-- A call to a function that resolves to no function at all, in a position where nothing
-- ever asks for its type. Resolution failing does not by itself make a procedure
-- unanalysable: only a column that would carry the unknown type does, so this one is
-- reported like any other. A function whose schema the search_path does not reach
-- resolves the same way as one that does not exist.
CREATE PROCEDURE test_unresolved_function_unused (INOUT sample refcursor)
LANGUAGE 'plpgsql' AS $$
BEGIN
    OPEN sample FOR
    SELECT  Persons.id
    FROM Persons
    WHERE no_such_function (Persons.id) > 1;
END;
$$;

-- DISTINCT ON over MORE THAN ONE expression. PostgreSQL takes a comma-separated list
-- there, so a grammar accepting a single expression drops the whole procedure rather
-- than the clause. The nullable third key is what earns this a place in the corpus:
-- DISTINCT ON treats nulls as equal, so every row carrying no value collapses into one,
-- and a caller relying on that is relying on the list being read whole.
CREATE PROCEDURE test_distinct_on_several (INOUT sample refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN sample FOR
    SELECT  DISTINCT ON (runs.kind, runs.id_farm, runs.id_node)
            runs.kind    AS kind,
            runs.id_farm AS id_farm,
            runs.id_node AS id_node,
            runs.started AS started
    FROM    (
            VALUES
            ('sweep', 1, 1, '2026-01-01'::timestamptz),
            ('sweep', 1, 2, '2026-01-02'::timestamptz),
            ('relay', 1, NULL, '2026-01-03'::timestamptz)
            ) runs (kind, id_farm, id_node, started)
    ORDER BY runs.kind, runs.id_farm, runs.id_node, runs.started DESC;
END;
$$;

-- The ranking window functions as result columns. PostgreSQL returns bigint for all three
-- of row_number, rank and dense_rank, and for arithmetic on them with an integer literal,
-- so the report has to say bigint: a column typed int is read as a boxed int and comes
-- back null for every row of the bigint the server sends.
CREATE PROCEDURE test_ranking_columns (INOUT sample refcursor)
LANGUAGE 'plpgsql'
AS $$
BEGIN
    OPEN sample FOR
    SELECT  ROW_NUMBER () OVER (ORDER BY Persons.id) AS row_num,
            RANK () OVER (ORDER BY Persons.lastname) AS rank_num,
            DENSE_RANK () OVER (PARTITION BY Persons.lastname ORDER BY Persons.id) AS dense_num,
            ROW_NUMBER () OVER (ORDER BY Persons.id) - 1 AS row_offset
    FROM ext.Persons AS Persons;
END;
$$;

-- DROP PROCEDURE dml_returning_into;
-- RETURNING ... INTO reads values from the affected row into variables, on UPDATE and DELETE
-- as on INSERT. The RETURNING list may hold expressions, and INTO may name several targets.
CREATE PROCEDURE dml_returning_into
(
    INOUT result refcursor
)
LANGUAGE 'plpgsql'
AS $$
DECLARE
       v_height int;
       v_id int;
       v_category varchar(30);
       v_name varchar(30);
BEGIN
    -- update, an expression read back into one variable
    UPDATE VoidThings
    SET height = VoidThings.height + 1
    WHERE VoidThings.id = 1
    RETURNING VoidThings.height - 1 INTO v_height;

    -- update, several columns into several variables
    UPDATE VoidThings
    SET stub = 0
    WHERE VoidThings.id = 2
    RETURNING VoidThings.id, VoidThings.category INTO v_id, v_category;

    -- delete
    DELETE FROM Rooms
    WHERE Rooms.id = 5
    RETURNING Rooms.name INTO v_name;

    OPEN result FOR
    SELECT v_height AS height, v_id AS id, v_category AS category, v_name AS name;
END;
$$;
