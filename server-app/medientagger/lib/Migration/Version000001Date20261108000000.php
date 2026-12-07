<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * Creates the private tag table.
 *
 * One row = one tag of one user on one file. Rows are always scoped by user_id;
 * no query in this app may read rows without a user_id condition.
 */
final class Version000001Date20261108000000 extends SimpleMigrationStep {
	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();

		if ($schema->hasTable('medientagger_tags')) {
			return null;
		}

		$table = $schema->createTable('medientagger_tags');
		$table->addColumn('id', Types::BIGINT, ['autoincrement' => true, 'notnull' => true, 'unsigned' => true]);
		$table->addColumn('user_id', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('file_id', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);
		// Tag as displayed (e.g. "Hund") and lowercased for case-insensitive prefix search.
		$table->addColumn('tag', Types::STRING, ['notnull' => true, 'length' => 64]);
		$table->addColumn('tag_lc', Types::STRING, ['notnull' => true, 'length' => 64]);
		// 'ai' = set by the local tagger, 'manual' = set by the user. Only 'ai' rows may be bulk-removed.
		$table->addColumn('source', Types::STRING, ['notnull' => true, 'length' => 16]);
		$table->addColumn('created_at', Types::BIGINT, ['notnull' => true, 'unsigned' => true]);

		$table->setPrimaryKey(['id']);
		$table->addUniqueIndex(['user_id', 'file_id', 'tag_lc'], 'medientagger_uniq');
		$table->addIndex(['user_id', 'tag_lc'], 'medientagger_user_tag');
		$table->addIndex(['file_id'], 'medientagger_file');

		return $schema;
	}
}
