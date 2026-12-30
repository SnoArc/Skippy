// ChatWindow: developer hooks (--test-chat, --test-sort, --test-pipeline).
#include "ChatWindow.h"
#if !defined(NDEBUG) || defined(SKIPPY_DEV_TOOLS)
#include "Bubble.h"
#include "ChatStore.h"
#include "HistoryDialog.h"
#include "I18n.h"
#include "SettingsDialog.h"
#include "SortingDialog.h"

#include <QApplication>
#include <QComboBox>
#include <QDateTime>
#include <QDialogButtonBox>
#include <QFile>
#include <QFrame>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QMessageBox>
#include <QPushButton>
#include <QScrollArea>
#include <QTableWidget>
#include <QTextDocumentFragment>
#include <QThread>
#include <QTimer>
#include <QToolButton>
#include <QTreeWidget>
#include <memory>

void ChatWindow::RunTestSort(const QString& outBase, const QString& folder, bool subfolders, const QString& profileDest)
{
	OpenSorting();   // loads the inbox list once
	if (!m_sorting) { QApplication::exit(2); return; }
	m_sorting->SetFolder(folder, subfolders);
	auto save = [this, outBase](const QString& tag)
		{
			m_sorting->grab().save(outBase + tag + ".png", "PNG");
			QFile f(outBase + tag + ".json");
			if (f.open(QIODevice::WriteOnly))
				f.write(QJsonDocument(QJsonObject{ { "status", m_sorting->StatusText() }, { "folders", QJsonArray::fromStringList(m_sorting->Folders()) },
					{ "rows", m_sorting->RowsForTest() } }).toJson());
		};
	auto timer{ new QTimer(this) };
	auto ticks{ std::make_shared<int>(0) };
	auto requested{ std::make_shared<bool>(false) };
	connect(timer, &QTimer::timeout, this, [=]
		{
			++*ticks;
			if (*ticks > 240) { timer->stop(); save("_timeout"); QApplication::exit(3); return; }   // 2 min
			if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList))) return;
			if (!*requested) { *requested = true; RequestSorting(); return; }   // the chosen folder (the reply reloads if needed)
			if (m_sortingReqKey != m_sorting->RequestKey()) return;
			timer->stop();
			save("");
			if (!profileDest.isEmpty())
			{
				m_sorting->SelectRowsWithoutDestination();
				m_sorting->ApplyProfileDestination(profileDest);
				save("_after");
			}
			m_sorting->close();
			QApplication::quit();
		});
	timer->start(500);
}

void ChatWindow::RunTestPipeline(const QString& outBase, const QString& preset, const QString& folder, const QString& planDir)
{
	NewChat();
	StartPipelineRun(preset, folder, QJsonArray{}, preset);
	auto stage{ std::make_shared<int>(0) };   // 0 = running, 1 = plan requested
	auto ticks{ std::make_shared<int>(0) };
	auto shotCard = [this](const QString& path)
		{
			ScrollToBottom();
			QApplication::processEvents();
			grab().save(path, "PNG");
			const auto cards{ findChildren<QFrame*>("nasResultsCard") };
			for (int i{ (int)cards.size() - 1 }; i >= 0; i--)
				if (cards[i]->isVisible()) { cards[i]->grab().save(QString(path).replace(".png", "_card.png"), "PNG"); break; }
		};
	auto* timer{ new QTimer(this) };
	connect(timer, &QTimer::timeout, this, [=]
		{
			if (++*ticks > 600) { timer->stop(); QApplication::exit(3); return; }   // 5 min
			if (*stage == 0 && m_activePipelineRunTurnId == 0)
			{
				shotCard(outBase + "_run.png");
				const Turn& last{ m_turns.last() };
				RequestPipelineOutputPlan(QJsonObject{ { "run_id", last.nasResults.value("run_id").toString() }, { "output_mode", "report_only" },
					{ "destination_dir", planDir }, { "output_stem", "launcher_test" } }, I18n::T("（パイプライン）一覧 CSV を保存する計画"));
				*stage = 1;
				return;
			}
			if (*stage == 1 && m_activeBulkPlanTurnId == 0)
			{
				timer->stop();
				shotCard(outBase + "_plan.png");
				QJsonArray turns;
				for (const Turn& t : m_turns)
					turns.append(QJsonObject{ { "question", t.question }, { "answer", t.answer }, { "error", t.error },
						{ "run_id", t.nasResults.value("run_id").toString() }, { "funnel_rows", t.nasResults.value("funnel").toArray().size() },
						{ "table_rows", t.nasResults.value("items").toArray().size() }, { "plan_op", t.nasPlan.value("operation_type").toString() },
						{ "plan_can_execute", t.nasPlan.value("can_execute").toBool() }, { "plan_state", t.nasPlanState } });
				QFile f(outBase + ".json");
				if (f.open(QIODevice::WriteOnly)) f.write(QJsonDocument(turns).toJson());
				if (!m_chatId.isEmpty()) ChatStore::DeleteChat(m_chatId);
				m_turns.clear();
				m_chatId.clear();
				QApplication::quit();
			}
		});
	timer->start(500);
}

void ChatWindow::RunTestChat(const QStringList& questions, const QString& mode, const QString& provider, const QString& model,
	const QString& outPath, int timeoutSec)
{
	auto selectData = [](QComboBox* box, const QString& value)
		{
			if (!box || value.isEmpty()) return;
			const int i{ box->findData(value) };
			if (i >= 0) box->setCurrentIndex(i);
		};
	NewChat();
	selectData(m_mode, mode);
	selectData(m_provider, provider);
	selectData(m_model, model);

	auto results{ std::make_shared<QJsonArray>() };
	auto index{ std::make_shared<int>(0) };
	auto started{ std::make_shared<qint64>(0) };
	auto waitingFor{ std::make_shared<int>(-1) };
	auto hold{ std::make_shared<bool>(false) };   // an "@…" step is still noting its result
	auto finish = [this, results, outPath, mode]
		{
			// Let pending layouts settle so the dumps below measure what the user actually sees.
			for (int i{ 0 }; i < 5; i++) { QApplication::processEvents(); QThread::msleep(40); }
			QFile f(outPath);
			if (f.open(QIODevice::WriteOnly))
				f.write(QJsonDocument(QJsonObject{ { "mode", mode }, { "provider", m_provider ? m_provider->currentData().toString() : QString() },
					{ "model", m_model ? m_model->currentData().toString() : QString() }, { "turns", *results },
					{ "plans", [this] {   // Dev check: what became of the plans
						QJsonArray a;
						for (const Turn& t : m_turns)
							if (!t.nasPlan.isEmpty()) a.append(QJsonObject{ { "state", t.nasPlanState }, { "summary", t.nasOpSummary }, { "server_running", m_localMcp.IsRunning() }, { "server_generation", m_localMcp.Generation() } });
						return a; }() },
					{ "model_box", [this] {   // Dev check: the model and effort boxes as the user sees them
						QJsonArray a;
						for (const QComboBox* b : { m_model, m_effort })
							for (int i{ 0 }; i < b->count(); i++)
								a.append(QString("%1%2 [%3]").arg(i == b->currentIndex() ? "*" : "", b->itemText(i), b->itemData(i).toString()));
						return a; }() },
					{ "table_dump", [this] {
						// Dev check: the cells of the last visible results table as drawn (number, checkbox, name).
						QJsonArray rowsOut;
						const auto tables{ findChildren<QTableWidget*>() };
						for (int ti{ (int)tables.size() - 1 }; ti >= 0; ti--)
						{
							QTableWidget* tw{ tables[ti] };
							if (!tw->isVisible() || tw->columnCount() < 7) continue;
							for (int r{ 0 }; r < tw->rowCount() && r < 30; r++)
							{
								auto* c0{ tw->item(r, 0) };
								auto* c1{ tw->item(r, 1) };
								rowsOut.append(QJsonObject{ { "row", r }, { "hidden", tw->isRowHidden(r) },
									{ "num", c0 ? c0->text() : QString("<null>") },
									{ "checkable", c0 ? c0->flags().testFlag(Qt::ItemIsUserCheckable) : false },
									{ "span", tw->columnSpan(r, 0) },
									{ "name", c1 ? c1->text() : QString("<null>") } });
							}
							break;
						}
						return rowsOut; }() },
					{ "layout_dump", [this] {
						// Dev check: the last answer label and the chat column, to find clipped text.
						QJsonObject o;
						const auto labels{ findChildren<QLabel*>("botText") };
						for (int i{ (int)labels.size() - 1 }; i >= 0; i--)
						{
							QLabel* l{ labels[i] };
							if (!l->isVisible() || l->text().isEmpty()) continue;
							o.insert("label_w", l->width()); o.insert("label_h", l->height());
							o.insert("label_hfw", l->heightForWidth(l->width()));
							o.insert("label_min_w", l->minimumSizeHint().width());
							o.insert("label_hint_w", l->sizeHint().width());
							QWidget* bubble{ l->parentWidget() };
							if (bubble)
							{
								o.insert("bubble_w", bubble->width()); o.insert("bubble_min_w", bubble->minimumSizeHint().width());
								// which parts force the width (visible widgets whose minimum width is large)
								QJsonArray wide;
								for (QWidget* w : bubble->findChildren<QWidget*>())
									if (w->isVisible() && w->minimumSizeHint().width() > 450)
										wide.append(QString("%1 %2 min=%3 fixedMin=%4 parent=%5 text=%6").arg(w->metaObject()->className(), w->objectName())
											.arg(w->minimumSizeHint().width()).arg(w->minimumWidth())
											.arg(w->parentWidget() ? w->parentWidget()->metaObject()->className() + QString(":") + w->parentWidget()->objectName() : QString())
											.arg(qobject_cast<QLabel*>(w) ? qobject_cast<QLabel*>(w)->text().left(40) : qobject_cast<QPushButton*>(w) ? qobject_cast<QPushButton*>(w)->text() : QString()));
								o.insert("wide_parts", wide);
							}
							break;
						}
						const auto areas{ findChildren<QScrollArea*>() };
						for (QScrollArea* a : areas) if (a->isVisible() && a->widget()) { o.insert("viewport_w", a->viewport()->width()); o.insert("content_w", a->widget()->width()); break; }
						return o; }() } }).toJson());
			// Dev check: SKIPPY_TEST_SHOT=<png> saves what the window shows (e.g. a funnel card) before quitting.
			if (const QString shot{ qEnvironmentVariable("SKIPPY_TEST_SHOT") }; !shot.isEmpty())
			{
				ScrollToBottom();
				QApplication::processEvents();
				grab().save(shot, "PNG");
				// …and the last result card on its own (the funnel table sits above the visible area).
				const auto cards{ findChildren<QFrame*>("nasResultsCard") };
				for (int i{ (int)cards.size() - 1 }; i >= 0; i--)
					if (cards[i]->isVisible()) { cards[i]->grab().save(QString(shot).replace(".png", "_card.png"), "PNG"); break; }
			}
			const QString chatId{ m_chatId };
			if (!chatId.isEmpty()) ChatStore::DeleteChat(chatId);   // the test chat never stays in the user's history
			// ~ChatWindow() saves the current chat: empty it first, or the deleted test chat is written back.
			m_turns.clear();
			m_chatId.clear();
			QApplication::quit();
		};
	auto timer{ new QTimer(this) };
	timer->setInterval(500);
	connect(timer, &QTimer::timeout, this, [=]
		{
			if (*hold) return;
			const qint64 now{ QDateTime::currentMSecsSinceEpoch() };
			if (*waitingFor >= 0)
			{
				const Turn* t{ nullptr };
				for (const Turn& x : m_turns) if (x.id == *waitingFor) t = &x;
				const bool finished{ t && (t->state == TurnState::Done || t->state == TurnState::Error || t->state == TurnState::Cancelled || t->state == TurnState::NoRag) && !Busy() };
				const bool timedOut{ now - *started > qint64(timeoutSec) * 1000 };
				if (!finished && !timedOut) return;
				if (timedOut && !finished) CancelCurrent();
				QJsonObject turn{ { "question", t ? t->question : QString() }, { "state", t ? TurnStateToString(t->state) : QString("missing") },
					{ "timed_out", timedOut && !finished }, { "seconds", double(now - *started) / 1000.0 } };
				if (t)
				{
					turn.insert("answer", t->answer);
					turn.insert("info", t->info);
					turn.insert("error", t->error);
					turn.insert("activity", t->activity);
					QJsonArray rows;
					for (const QJsonValue& v : t->nasResults.value("items").toArray())
					{
						const QJsonObject o{ v.toObject() };
						rows.append(QJsonObject{ { "name", o.value("name") }, { "path", o.value("path") }, { "type", o.value("type") },
							{ "matches", o.value("matches") }, { "is_folder", o.value("is_folder") } });
						if (rows.size() >= 60) break;
					}
					turn.insert("results", QJsonObject{ { "title", t->nasResults.value("title") }, { "total_count", t->nasResults.value("total_count") }, { "rows", rows } });
					QJsonArray planRows;
					for (const char* key : { "all_items", "items" })
					{
						if (!planRows.isEmpty()) break;
						for (const QJsonValue& v : t->nasPlan.value(key).toArray())
						{
							const QJsonObject o{ v.toObject() };
							planRows.append(QJsonObject{ { "source", o.value("source").toString(o.value("s").toString()) },
								{ "destination", o.value("destination").toString(o.value("d").toString()) },
								{ "status", o.value("status").toString(o.value("st").toString()) }, { "reason", o.value("reason").toString(o.value("r").toString()) } });
						}
					}
					turn.insert("plan", QJsonObject{ { "action", t->nasPlan.value("action").toString(t->nasPlan.value("operation_type").toString()) },
						{ "can_execute", t->nasPlan.value("can_execute") }, { "state", t->nasPlanState }, { "rows", planRows } });
				}
				results->append(turn);
				*waitingFor = -1;
				(*index)++;
			}
			if (Busy() || m_closeBox || m_stopLocalLater) return;
			if (*index >= questions.size()) { timer->stop(); finish(); return; }
			*started = now;
			// "@retry N" presses 再試行 on the N-th turn of the test chat.
			if (questions[*index].startsWith("@retry "))
			{
				const int n{ questions[*index].mid(7).toInt() - 1 };
				if (n >= 0 && n < m_turns.size())
				{
					Retry(m_turns[n].id);
					*waitingFor = m_turns[n].id;   // Retry gives the turn a fresh id
				}
				else (*index)++;
				return;
			}
			// "@ask": shows the closing question for a running AI installation and presses its cancel-and-close button.
			if (questions[*index] == "@ask")
			{
				(*index)++;
				AskBeforeClose(false);
				m_closeBox->grab().save(outPath + "_ask.png", "PNG");
				for (QAbstractButton* b : m_closeBox->buttons())
					if (m_closeBox->buttonRole(b) == QMessageBox::DestructiveRole) { b->click(); break; }
				return;
			}
			// "@run N [settings <server exe>|wait|stop|stay]" executes the plan of the N-th turn. 0.8 s later: saves another このPC
			// server path in the Settings window, or closing the window and pressing that button of the question.
			if (questions[*index].startsWith("@run "))
			{
				const QStringList parts{ questions[*index].split(' ') };
				(*index)++;
				const int n{ parts.value(1).toInt() - 1 };
				if (n < 0 || n >= m_turns.size()) return;
				ExecuteNasPlan(m_turns[n].id);
				const QString then{ parts.value(2) }, path{ parts.mid(3).join(' ') };
				if (then.isEmpty()) return;
				QTimer::singleShot(800, this, [this, then, path, outPath, results]
					{
						QJsonObject r{ { "then", then }, { "running", FileWorkRunning() }, { "server_generation", m_localMcp.Generation() } };
						if (then == "settings")
						{
							auto note{ std::make_shared<QString>() };
							auto* press{ new QTimer(this) };
							connect(press, &QTimer::timeout, this, [path, note]
								{
									QWidget* top{ QApplication::activeModalWidget() };
									if (auto* d{ qobject_cast<SettingsDialog*>(top) })
									{
										for (QLineEdit* e : d->findChildren<QLineEdit*>())
											if (e->text().endsWith("LocalFiles.Mcp.exe")) e->setText(path);
										for (QDialogButtonBox* b : d->findChildren<QDialogButtonBox*>())
											for (QAbstractButton* k : b->buttons())
												if (b->buttonRole(k) == QDialogButtonBox::AcceptRole) { k->click(); return; }
									}
									else if (auto* m{ qobject_cast<QMessageBox*>(top) }) { *note = m->text(); m->accept(); }
								});
							press->start(300);
							OpenSettings();
							delete press;
							r.insert("note", *note);
							r.insert("later", m_stopLocalLater);
							r.insert("still_running", FileWorkRunning());
						}
						else
						{
							r.insert("closed_at_once", close());
							if (m_closeBox)
							{
								r.insert("question", m_closeBox->text());
								m_closeBox->grab().save(outPath + "_ask.png", "PNG");
								const auto role{ then == "wait" ? QMessageBox::AcceptRole : then == "stop" ? QMessageBox::DestructiveRole : QMessageBox::RejectRole };
								for (QAbstractButton* b : m_closeBox->buttons())
									if (m_closeBox->buttonRole(b) == role) { b->click(); break; }
								QTimer::singleShot(100, this, [this, outPath] { if (m_closeBox) m_closeBox->grab().save(outPath + "_waiting.png", "PNG"); });
							}
						}
						results->append(r);
					});
				return;
			}
			auto texts = [](QWidget* w)
				{
					QJsonArray a;
					for (QLabel* l : w->findChildren<QLabel*>()) if (l->isVisible() && !l->text().isEmpty()) a.append(QTextDocumentFragment::fromHtml(l->text()).toPlainText().left(300));
					for (QPushButton* b : w->findChildren<QPushButton*>("choiceButton")) if (b->isVisible()) a.append("button: " + b->text().replace("&&", "&"));
					return a;
				};
			// "@reopen": saves the chat and opens it again from the disk, as a click in the chat list does.
			if (questions[*index] == "@reopen")
			{
				(*index)++;
				const QString id{ m_chatId };
				const QJsonArray before{ texts(m_turns.last().bot) };
				*hold = true;
				NewChat();
				OpenChat(id);
				QTimer::singleShot(400, this, [this, results, texts, before, hold]
					{ *hold = false; results->append(QJsonObject{ { "then", "reopen" }, { "before", before }, { "after", texts(m_turns.last().bot) } }); });
				return;
			}
			// "@history": what the history window shows.
			if (questions[*index] == "@history")
			{
				(*index)++;
				*hold = true;
				OpenHistory();
				QTimer::singleShot(1500, this, [this, results, outPath, hold]
					{
						*hold = false;
						QJsonArray rows;
						if (auto* tree{ m_history->findChild<QTreeWidget*>() })
							for (int i{ 0 }; i < tree->topLevelItemCount(); i++)
								rows.append(QString("%1 | %2 | %3").arg(tree->topLevelItem(i)->text(1), tree->topLevelItem(i)->text(2), tree->topLevelItem(i)->text(3)));
						m_history->grab().save(outPath + "_history.png", "PNG");
						m_history->close();
						results->append(QJsonObject{ { "then", "history" }, { "rows", rows } });
					});
				return;
			}
			// "@sorting <ms>": opens the sorting window on the whole PC, closes it after <ms>, opens it again and waits for its list.
			if (questions[*index].startsWith("@sorting "))
			{
				const int ms{ questions[*index].mid(9).toInt() };
				(*index)++;
				*hold = true;
				OpenSorting(true);
				QTimer::singleShot(ms, this, [this, results, hold]
					{
						const bool wasBusy{ m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList)) };
						m_sorting->close();
						QTimer::singleShot(0, this, [this, results, wasBusy, hold]
							{
								OpenSorting(true);
								auto* poll{ new QTimer(this) };
								poll->start(500);
								connect(poll, &QTimer::timeout, this, [this, results, wasBusy, hold, poll]
									{
										if (m_localMcp.HasPendingRequest(RequestId::Make(Req::SortingList))) return;
										poll->deleteLater();
										*hold = false;
										results->append(QJsonObject{ { "then", "sorting" }, { "closed_while_loading", wasBusy }, { "status", m_sorting->StatusText() },
											{ "rows", m_sorting->RowsForTest().size() } });
										m_sorting->close();
									});
							});
					});
				return;
			}
			// "@stop <ms> <question>": presses ■ that long after sending, and notes what the answer shows before and after.
			if (questions[*index].startsWith("@stop "))
			{
				const int ms{ questions[*index].section(' ', 1, 1).toInt() };
				const QString what{ questions[*index].section(' ', 2) };
				if (what.startsWith("@pipeline "))   // "@pipeline <preset> <folder>": a direct pipeline run
					StartPipelineRun(what.section(' ', 1, 1), what.section(' ', 2), QJsonArray{}, what.section(' ', 1, 1));
				else if (what.startsWith("@dups ") && !m_turns.isEmpty())   // "@dups <kept file>|<copy>|…": the duplicate view's Recycle Bin button
				{
					const QStringList files{ what.mid(6).split('|') };
					m_turns.last().bot->onRecycleDuplicates(files.mid(1), files.mid(0, 1));
				}
				else
				{
					m_input->setPlainText(what);
					Send();
				}
				if (m_turns.isEmpty()) { (*index)++; return; }
				*waitingFor = m_turns.last().id;
				*hold = true;
				QTimer::singleShot(ms, this, [this, results, texts, hold]
					{
						const QJsonArray before{ texts(m_turns.last().bot) };
						const bool button{ m_stop->isVisible() };
						CancelCurrent();
						QTimer::singleShot(1500, this, [this, results, texts, before, button, hold]
							{ *hold = false; results->append(QJsonObject{ { "then", "stop" }, { "stop_button", button }, { "before", before }, { "after", texts(m_turns.last().bot) },
								{ "still_pending", m_localMcp.HasPendingRequest(RequestId::Make(Req::LooseSort, m_turns.last().id)) || m_localMcp.HasPendingRequest(RequestId::Make(Req::Plan, m_turns.last().id))
									|| m_localMcp.HasPendingRequest(RequestId::Make(Req::PipelineRun, m_turns.last().id)) } }); });
					});
				return;
			}
			// Send the next question through the normal composer path ("@drop …": the このPC server stops right after it).
			const bool drop{ questions[*index].startsWith("@drop ") };
			m_input->setPlainText(drop ? questions[*index].mid(6) : questions[*index]);
			const int before{ m_turns.isEmpty() ? 0 : m_turns.last().id };
			Send();
			if (drop) QTimer::singleShot(20, this, [this] { m_localMcp.Stop(); });
			if (!m_turns.isEmpty() && m_turns.last().id != before) *waitingFor = m_turns.last().id;
			else { results->append(QJsonObject{ { "question", questions[*index] }, { "state", "not_sent" } }); (*index)++; }
		});
	QTimer::singleShot(3000, timer, [timer] { timer->start(); });   // let the servers start first
}
#endif
