-- Creates or upgrades MySQL/MariaDB streaming tables, procedures, and queries. Run MySQL-Main.sql first.
-- Pause client-side stream publishers, drain in-flight publishes, then stop all silos using this database.
-- Save procedure-specific grants before running the script. Dropping a procedure can remove its grants.
-- Procedure replacement commits through separate DDL statements. If interrupted, rerun the complete script.
-- After all required scripts succeed, restore and verify the grants before restarting silos and publishers.
-- Existing queued messages, sequence numbers, eviction schedules, and dead letters are preserved.

CREATE TABLE IF NOT EXISTS OrleansStreamMessageSequence
(
    MessageId BIGINT NOT NULL
);
INSERT INTO OrleansStreamMessageSequence
SELECT 0
WHERE NOT EXISTS (SELECT * FROM OrleansStreamMessageSequence);

CREATE TABLE IF NOT EXISTS OrleansStreamMessage
(
	/* Identifies the application */
	ServiceId NVARCHAR(150) NOT NULL,

    /* Identifies the provider within the application */
    ProviderId NVARCHAR(150) NOT NULL,

	/* Identifies the individual queue shard as configured in the provider*/
	QueueId NVARCHAR(150) NOT NULL,

	/* The unique ascending number of the queued message */
	MessageId BIGINT NOT NULL,

	/* The number of times the event was dequeued */
	Dequeued INT NOT NULL,

	/* The UTC time at which the event will become visible */
	VisibleOn DATETIME(6) NOT NULL,

	/* The UTC time at which the event will expire */
	ExpiresOn DATETIME(6) NOT NULL,

    /* The UTC time at which the event was created - troubleshooting only */
	CreatedOn DATETIME(6) NOT NULL,

    /* The UTC time at which the event was updated - troubleshooting only */
	ModifiedOn DATETIME(6) NOT NULL,

	/* The arbitrarily large payload of the event */
	Payload LONGBLOB NOT NULL,

	/* This PK supports the various ordered scanning queries. */
	PRIMARY KEY (ServiceId, ProviderId, QueueId, MessageId)
);

CREATE TABLE IF NOT EXISTS OrleansStreamDeadLetter
(
	/* Identifies the application */
	ServiceId NVARCHAR(150) NOT NULL,

    /* Identifies the provider within the application */
    ProviderId NVARCHAR(150) NOT NULL,

	/* Identifies the individual queue shard as configured in the provider*/
	QueueId NVARCHAR(150) NOT NULL,

	/* The unique ascending number of the queued message */
	MessageId BIGINT NOT NULL,

	/* The number of times the event was dequeued */
	Dequeued INT NOT NULL,

	/* The UTC time at which the event will become visible */
	VisibleOn DATETIME(6) NOT NULL,

	/* The UTC time at which the event will expire */
	ExpiresOn DATETIME(6) NOT NULL,

    /* The UTC time at which the event was created - troubleshooting only */
	CreatedOn DATETIME(6) NOT NULL,

    /* The UTC time at which the event was updated - troubleshooting only */
	ModifiedOn DATETIME(6) NOT NULL,

    /* The UTC time at which the event was given up on - troubleshooting only */
	DeadOn DATETIME(6) NOT NULL,

	/* The UTC time at which the event is scheduled to be removed from dead letters */
	RemoveOn DATETIME(6) NOT NULL,

	/* The arbitrarily large payload of the event */
	Payload LONGBLOB NULL,

	/* This PK supports the various ordered scanning queries. */
	PRIMARY KEY (ServiceId, ProviderId, QueueId, MessageId)
);

CREATE TABLE IF NOT EXISTS OrleansStreamControl
(
	/* Identifies the application */
	ServiceId NVARCHAR(150) NOT NULL,

    /* Identifies the provider within the application */
    ProviderId NVARCHAR(150) NOT NULL,

	/* Identifies the individual queue shard as configured in the provider */
	QueueId NVARCHAR(150) NOT NULL,

    /* The next due schedule for messages to be evicted */
    EvictOn DATETIME(6) NOT NULL,

    /* Each row represents a flat configuration object for an individual queue */
	PRIMARY KEY (ServiceId, ProviderId, QueueId)
);

DROP PROCEDURE IF EXISTS QueueStreamMessage;

DELIMITER $$

CREATE PROCEDURE QueueStreamMessage
(
    IN _ServiceId NVARCHAR(150),
    IN _ProviderId NVARCHAR(150),
    IN _QueueId NVARCHAR(150),
    IN _Payload LONGBLOB,
    IN _ExpiryTimeout INT
)
BEGIN

DECLARE _Now DATETIME(6) DEFAULT UTC_TIMESTAMP(6);
DECLARE _ExpiresOn DATETIME(6) DEFAULT DATE_ADD(_Now, INTERVAL _ExpiryTimeout SECOND);
DECLARE _MessageId BIGINT;

UPDATE OrleansStreamMessageSequence
SET MessageId = LAST_INSERT_ID(MessageId + 1);

SET _MessageId = LAST_INSERT_ID();

INSERT INTO OrleansStreamMessage
(
    ServiceId,
    ProviderId,
    QueueId,
    MessageId,
    Dequeued,
    VisibleOn,
    ExpiresOn,
    CreatedOn,
    ModifiedOn,
    Payload
)
VALUES
(
    _ServiceId,
    _ProviderId,
    _QueueId,
    _MessageId,
    0,
    _Now,
    _ExpiresOn,
    _Now,
    _Now,
    _Payload
);

SELECT
    _ServiceId AS ServiceId,
    _ProviderId AS ProviderId,
    _QueueId AS QueueId,
    _MessageId AS MessageId;

END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'QueueStreamMessageKey',
	'CALL QueueStreamMessage(@ServiceId, @ProviderId, @QueueId, @Payload, @ExpiryTimeout)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);

DROP PROCEDURE IF EXISTS GetStreamMessages;

DELIMITER $$

CREATE PROCEDURE GetStreamMessages
(
    IN _ServiceId NVARCHAR(150),
    IN _ProviderId NVARCHAR(150),
	IN _QueueId NVARCHAR(150),
    IN _MaxCount INT,
	IN _MaxAttempts INT,
	IN _VisibilityTimeout INT,
    IN _RemovalTimeout INT,
    IN _EvictionInterval INT,
    IN _EvictionBatchSize INT
)
BEGIN

DECLARE _Now DATETIME(6) DEFAULT UTC_TIMESTAMP(6);
DECLARE _VisibleOn DATETIME(6) DEFAULT DATE_ADD(_Now, INTERVAL _VisibilityTimeout SECOND);
DECLARE _NextEvictOn TIMESTAMP(6) DEFAULT DATE_ADD(_Now, INTERVAL _EvictionInterval SECOND);
DECLARE _EvictOn DATETIME(6);
DECLARE _Count INT;
DECLARE EXIT HANDLER FOR SQLEXCEPTION
BEGIN
    ROLLBACK;
    RESIGNAL;
END;

-- get the next eviction schedule
SET _EvictOn =
(
    SELECT EvictOn
    FROM OrleansStreamControl
    WHERE
        ServiceId = _ServiceId
        AND ProviderId = _ProviderId
        AND QueueId = _QueueId
);

-- initialize the control row as necessary
IF _EvictOn IS NULL THEN

    -- race to initialize the control row
    INSERT OrleansStreamControl
    (
        ServiceId,
        ProviderId,
        QueueId,
        EvictOn
    )
    VALUES
    (
        _ServiceId,
        _ProviderId,
        _QueueId,
        _NextEvictOn
    )
    ON DUPLICATE KEY
    UPDATE
        EvictOn = EvictOn;

    -- read the winning update
    SET _EvictOn =
    (
        SELECT EvictOn
        FROM OrleansStreamControl
        WHERE
            ServiceId = _ServiceId
            AND ProviderId = _ProviderId
            AND QueueId = _QueueId
    );

END IF;

IF _EvictOn <= _Now THEN

    -- race to update the control row
    UPDATE OrleansStreamControl
    SET EvictOn = _NextEvictOn
    WHERE
        ServiceId = _ServiceId
        AND ProviderId = _ProviderId
        AND QueueId = _QueueId
        AND EvictOn <= _Now;

    -- if we won the race then we also run eviction
    IF ROW_COUNT() > 0 THEN
        CALL EvictStreamMessages(_ServiceId, _ProviderId, _QueueId, _EvictionBatchSize, _MaxAttempts, _RemovalTimeout);
        CALL EvictStreamDeadLetters(_ServiceId, _ProviderId, _QueueId, _EvictionBatchSize);
    END IF;

END IF;

START TRANSACTION;

-- Temporary tables survive rollback. Each batch starts clean even on a pooled session
-- returned by an interrupted call which never reached its final DROP.
DROP TEMPORARY TABLE IF EXISTS _Batch;

/* elect the batch of messages to dequeue and lock them in order */
CREATE TEMPORARY TABLE _Batch
(
    ServiceId NVARCHAR(150) NOT NULL,
    ProviderId NVARCHAR(150) NOT NULL,
    QueueId NVARCHAR(150) NOT NULL,
    MessageId BIGINT NOT NULL
);

INSERT INTO _Batch (ServiceId, ProviderId, QueueId, MessageId)
SELECT
	ServiceId,
    ProviderId,
	QueueId,
	MessageId
FROM
    OrleansStreamMessage
WHERE
    ServiceId = _ServiceId
    AND ProviderId = _ProviderId
    AND QueueId = _QueueId
    AND Dequeued < _MaxAttempts
    AND VisibleOn <= _Now
    AND ExpiresOn > _Now
ORDER BY
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
LIMIT _MaxCount
FOR UPDATE SKIP LOCKED;

/* update the message batch */
UPDATE OrleansStreamMessage AS M
INNER JOIN _Batch AS B
    ON M.ServiceId = B.ServiceId
    AND M.ProviderId = B.ProviderId
    AND M.QueueId = B.QueueId
    AND M.MessageId = B.MessageId
SET
    M.Dequeued = M.Dequeued + 1,
    M.VisibleOn = _VisibleOn,
    M.ModifiedOn = _Now;

/* return the updated batch */
SELECT
	M.ServiceId,
    M.ProviderId,
	M.QueueId,
	M.MessageId,
	M.Dequeued,
	M.VisibleOn,
	M.ExpiresOn,
	M.CreatedOn,
	M.ModifiedOn,
	M.Payload
FROM
    OrleansStreamMessage AS M
    INNER JOIN _Batch AS B
        ON M.ServiceId = B.ServiceId
        AND M.ProviderId = B.ProviderId
        AND M.QueueId = B.QueueId
        AND M.MessageId = B.MessageId
ORDER BY
    M.MessageId;

DROP TEMPORARY TABLE _Batch;

COMMIT;

END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'GetStreamMessagesKey',
	'CALL GetStreamMessages(@ServiceId, @ProviderId, @QueueId, @MaxCount, @MaxAttempts, @VisibilityTimeout, @RemovalTimeout, @EvictionInterval, @EvictionBatchSize)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);

DROP PROCEDURE IF EXISTS ConfirmStreamMessages;

DELIMITER $$

CREATE PROCEDURE ConfirmStreamMessages
(
    IN _ServiceId NVARCHAR(150),
    IN _ProviderId NVARCHAR(150),
    IN _QueueId NVARCHAR(150),
    IN _Items LONGTEXT
)
BEGIN

DECLARE _Delimiter1 NVARCHAR(1) DEFAULT '|';
DECLARE _Delimiter2 NVARCHAR(1) DEFAULT ':';
DECLARE _Value LONGTEXT;
DECLARE _MessageId BIGINT;
DECLARE _Dequeued INT;
DECLARE EXIT HANDLER FOR SQLEXCEPTION
BEGIN
    ROLLBACK;
    RESIGNAL;
END;

SET _Items = CONCAT(_Items, _Delimiter1);

/* parse the message identifiers to be deleted */
DROP TEMPORARY TABLE IF EXISTS _ItemsTable, _Batch;
CREATE TEMPORARY TABLE _ItemsTable
(
    ServiceId NVARCHAR(150) NOT NULL,
    ProviderId NVARCHAR(150) NOT NULL,
    QueueId NVARCHAR(150) NOT NULL,
    MessageId BIGINT NOT NULL,
    Dequeued INT NOT NULL,

    PRIMARY KEY (ServiceId, ProviderId, QueueId, MessageId)
);

WHILE LOCATE(_Delimiter1, _Items) > 0 DO

    SET _Value = SUBSTRING_INDEX(_Items, _Delimiter1, 1);
    SET _MessageId = CAST(SUBSTRING_INDEX(_Value, _Delimiter2, 1) AS UNSIGNED);
    SET _Dequeued = CAST(SUBSTRING_INDEX(_Value, _Delimiter2, -1) AS SIGNED);

    INSERT INTO _ItemsTable
    (
        ServiceId,
        ProviderId,
        QueueId,
        MessageId,
        Dequeued
    )
    VALUES
    (
        _ServiceId,
        _ProviderId,
        _QueueId,
        _MessageId,
        _Dequeued
    );

    SET _Items = SUBSTRING(_Items, LOCATE(_Delimiter1, _Items) + 1);

END WHILE;

START TRANSACTION;

/* elect the batch of messages to confirm and lock them in order */
CREATE TEMPORARY TABLE _Batch
(
    ServiceId NVARCHAR(150) NOT NULL,
    ProviderId NVARCHAR(150) NOT NULL,
    QueueId NVARCHAR(150) NOT NULL,
    MessageId BIGINT NOT NULL
);

INSERT INTO _Batch (ServiceId, ProviderId, QueueId, MessageId)
SELECT
	M.ServiceId,
    M.ProviderId,
    M.QueueId,
    M.MessageId
FROM
	OrleansStreamMessage AS M
    INNER JOIN _ItemsTable AS I
        ON M.ServiceId = I.ServiceId
        AND M.ProviderId = I.ProviderId
        AND M.QueueId = I.QueueId
        AND M.MessageId = I.MessageId
        AND M.Dequeued = ABS(I.Dequeued)
ORDER BY
    M.ServiceId,
    M.ProviderId,
    M.QueueId,
	M.MessageId
FOR UPDATE;

IF EXISTS (SELECT 1 FROM _ItemsTable WHERE Dequeued < 0) THEN
    /* negative dequeue receipts release messages for immediate redelivery */
    UPDATE OrleansStreamMessage AS M
    INNER JOIN _Batch AS B
        ON M.ServiceId = B.ServiceId
        AND M.ProviderId = B.ProviderId
        AND M.QueueId = B.QueueId
        AND M.MessageId = B.MessageId
    SET
        M.VisibleOn = UTC_TIMESTAMP(6),
        M.ModifiedOn = UTC_TIMESTAMP(6);
ELSE
    /* delete the elected batch */
    DELETE M
    FROM OrleansStreamMessage AS M
    INNER JOIN _Batch AS B
        ON M.ServiceId = B.ServiceId
        AND M.ProviderId = B.ProviderId
        AND M.QueueId = B.QueueId
        AND M.MessageId = B.MessageId;
END IF;

/* return the ack */
SELECT
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
FROM
    _Batch;

DROP TEMPORARY TABLE _Batch;
DROP TEMPORARY TABLE _ItemsTable;

COMMIT;
END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'ConfirmStreamMessagesKey',
	'CALL ConfirmStreamMessages(@ServiceId, @ProviderId, @QueueId, @Items)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);

DROP PROCEDURE IF EXISTS FailStreamMessage;

DELIMITER $$

CREATE PROCEDURE FailStreamMessage
(
    IN _ServiceId NVARCHAR(150),
    IN _ProviderId NVARCHAR(150),
    IN _QueueId NVARCHAR(150),
    IN _MessageId BIGINT,
    IN _MaxAttempts INT,
    IN _RemovalTimeout INT
)
BEGIN

DECLARE _Now DATETIME(6) DEFAULT UTC_TIMESTAMP(6);
DECLARE _RemoveOn DATETIME(6) DEFAULT DATE_ADD(_Now, INTERVAL _RemovalTimeout SECOND);
DECLARE EXIT HANDLER FOR SQLEXCEPTION
BEGIN
    ROLLBACK;
    RESIGNAL;
END;

/* if the message can still be dequeued then attempt to mark it visible again */
UPDATE OrleansStreamMessage
SET
    VisibleOn = _Now,
    ModifiedOn = _Now
WHERE
    ServiceId = _ServiceId
    AND ProviderId = _ProviderId
    AND QueueId = _QueueId
    AND MessageId = _MessageId
    AND Dequeued < _MaxAttempts;

IF ROW_COUNT() = 0 THEN

    START TRANSACTION;

    /* otherwise attempt to move the message to dead letters */
    DROP TEMPORARY TABLE IF EXISTS Deleted;
    CREATE TEMPORARY TABLE Deleted AS
    SELECT
        *
    FROM
        OrleansStreamMessage
    WHERE
        ServiceId = _ServiceId
        AND ProviderId = _ProviderId
        AND QueueId = _QueueId
        AND MessageId = _MessageId;

    DELETE FROM OrleansStreamMessage
    WHERE
        ServiceId = _ServiceId
        AND ProviderId = _ProviderId
        AND QueueId = _QueueId
        AND MessageId = _MessageId;

    INSERT INTO OrleansStreamDeadLetter
    (
        ServiceId,
        ProviderId,
        QueueId,
        MessageId,
        Dequeued,
        VisibleOn,
        ExpiresOn,
        CreatedOn,
        ModifiedOn,
        DeadOn,
        RemoveOn,
        Payload
    )
    SELECT
        ServiceId,
        ProviderId,
        QueueId,
        MessageId,
        Dequeued,
        VisibleOn,
        ExpiresOn,
        CreatedOn,
        ModifiedOn,
        _Now AS DeadOn,
        _RemoveOn AS RemoveOn,
        Payload
    FROM
        Deleted;

    DROP TEMPORARY TABLE Deleted;

    COMMIT;

END IF;

END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'FailStreamMessageKey',
	'CALL FailStreamMessage(@ServiceId, @ProviderId, @QueueId, @MessageId, @MaxAttempts, @RemovalTimeout)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);

DROP PROCEDURE IF EXISTS EvictStreamMessages;

DELIMITER $$

CREATE PROCEDURE EvictStreamMessages
(
	IN _ServiceId NVARCHAR(150),
    IN _ProviderId NVARCHAR(150),
	IN _QueueId NVARCHAR(150),
	IN _BatchSize INT,
	IN _MaxAttempts INT,
	IN _RemovalTimeout INT
)
BEGIN

DECLARE _Now DATETIME(6) DEFAULT UTC_TIMESTAMP();
DECLARE _RemoveOn DATETIME(6) DEFAULT DATE_ADD(_Now, INTERVAL _RemovalTimeout SECOND);
DECLARE EXIT HANDLER FOR SQLEXCEPTION
BEGIN
    ROLLBACK;
    RESIGNAL;
END;

START TRANSACTION;

/* elect the batch of messages to move and lock them in order */
DROP TEMPORARY TABLE IF EXISTS _Batch;
CREATE TEMPORARY TABLE _Batch
(
    ServiceId NVARCHAR(150) NOT NULL,
    ProviderId NVARCHAR(150) NOT NULL,
    QueueId NVARCHAR(150) NOT NULL,
    MessageId BIGINT NOT NULL
);

INSERT INTO _Batch (ServiceId, ProviderId, QueueId, MessageId)
SELECT
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
FROM
    OrleansStreamMessage
WHERE
    ServiceId = _ServiceId
    AND ProviderId = _ProviderId
    AND QueueId = _QueueId
    AND
	(
		-- a message is no longer dequeueable if the last attempt timed out
		(Dequeued >= _MaxAttempts AND VisibleOn <= _Now)
		OR
		-- a message is no longer dequeueable if it has expired regardless
		(ExpiresOn <= _Now)
	)
ORDER BY
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
LIMIT _BatchSize
FOR UPDATE SKIP LOCKED;

/* copy the messages to dead letters */
INSERT INTO OrleansStreamDeadLetter
(
    ServiceId,
    ProviderId,
    QueueId,
    MessageId,
    Dequeued,
    VisibleOn,
    ExpiresOn,
    CreatedOn,
    ModifiedOn,
    DeadOn,
    RemoveOn,
    Payload
)
SELECT
    M.ServiceId,
    M.ProviderId,
    M.QueueId,
    M.MessageId,
    M.Dequeued,
    M.VisibleOn,
    M.ExpiresOn,
    M.CreatedOn,
    M.ModifiedOn,
    _Now,
    _RemoveOn,
    M.Payload
FROM
    OrleansStreamMessage AS M
    INNER JOIN _Batch AS B
        ON M.ServiceId = B.ServiceId
        AND M.ProviderId = B.ProviderId
        AND M.QueueId = B.QueueId
        AND M.MessageId = B.MessageId;

/* delete elected messages from the source now */
DELETE M
FROM OrleansStreamMessage AS M
INNER JOIN _Batch AS B
    ON M.ServiceId = B.ServiceId
    AND M.ProviderId = B.ProviderId
    AND M.QueueId = B.QueueId
    AND M.MessageId = B.MessageId;

DROP TEMPORARY TABLE _Batch;

COMMIT;

END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'EvictStreamMessagesKey',
	'CALL EvictStreamMessages(@ServiceId, @ProviderId, @QueueId, @BatchSize, @MaxAttempts, @RemovalTimeout)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);

DROP PROCEDURE IF EXISTS EvictStreamDeadLetters;

DELIMITER $$

CREATE PROCEDURE EvictStreamDeadLetters
(
	_ServiceId NVARCHAR(150),
    _ProviderId NVARCHAR(150),
	_QueueId NVARCHAR(150),
	_BatchSize INT
)
BEGIN

DECLARE _Now DATETIME(6) DEFAULT UTC_TIMESTAMP();
DECLARE EXIT HANDLER FOR SQLEXCEPTION
BEGIN
    ROLLBACK;
    RESIGNAL;
END;

START TRANSACTION;

/* elect the batch of messages to remove */
DROP TEMPORARY TABLE IF EXISTS _Batch;
CREATE TEMPORARY TABLE _Batch
(
    ServiceId NVARCHAR(150) NOT NULL,
    ProviderId NVARCHAR(150) NOT NULL,
    QueueId NVARCHAR(150) NOT NULL,
    MessageId BIGINT NOT NULL
);

INSERT INTO _Batch (ServiceId, ProviderId, QueueId, MessageId)
SELECT
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
FROM
    OrleansStreamDeadLetter
WHERE
    ServiceId = _ServiceId
    AND ProviderId = _ProviderId
    AND QueueId = _QueueId
    AND RemoveOn <= _Now
ORDER BY
    ServiceId,
    ProviderId,
    QueueId,
    MessageId
LIMIT _BatchSize
FOR UPDATE SKIP LOCKED;

/* now delete the locked messages */
DELETE M
FROM OrleansStreamDeadLetter AS M
INNER JOIN _Batch AS B
    ON M.ServiceId = B.ServiceId
    AND M.ProviderId = B.ProviderId
    AND M.QueueId = B.QueueId
    AND M.MessageId = B.MessageId;

DROP TEMPORARY TABLE _Batch;

COMMIT;

END$$

DELIMITER ;

INSERT INTO OrleansQuery
(
	QueryKey,
	QueryText
)
VALUES
(
	'EvictStreamDeadLettersKey',
	'CALL EvictStreamDeadLetters(@ServiceId, @ProviderId, @QueueId, @BatchSize)'
)
ON DUPLICATE KEY UPDATE QueryText = VALUES(QueryText);