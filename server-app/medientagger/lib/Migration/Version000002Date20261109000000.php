<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * API token table: at most one token per user, stored ONLY as SHA-256 hash.
 */
final class Version000002Date20261109000000 extends SimpleMigrationStep {
	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();

		if ($schema->hasTable('medientagger_tokens')) {
			return null;
		}

		$table = $schema->createTable('medientagger_tokens');
		$table->addColumn('id', Types::BIGINT, ['autoincrement' => true, 'notnull' => true, 'unsigned' => true]);
		$table->addColumn('user_id', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('token_hash', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('created_at', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);
		$table->addColumn('last_used_at', Types::BIGINT, ['notnull' => false, 'unsigned' => true]);

		$table->setPrimaryKey(['id']);
		$table->addUniqueIndex(['user_id'], 'medientagger_tok_user');
		$table->addUniqueIndex(['token_hash'], 'medientagger_tok_hash');

		return $schema;
	}
}
