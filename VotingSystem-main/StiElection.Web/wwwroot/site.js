document.addEventListener('DOMContentLoaded',()=>{
  const electionPath=document.querySelector('meta[name="election-path-base"]')?.content||'';
  const electionId=document.querySelector('meta[name="active-election-id"]')?.content;
  const pagePath=location.pathname.slice(electionPath.length);
  const adminAction=electionPath+'/admin/action';
  document.querySelector('.voting-code-popup')?.showModal();
  document.querySelectorAll('.attachment-field').forEach(field=>{
    const input=field.querySelector('input[type="file"]');
    const list=field.querySelector('.attachment-list');
    let imageUrls=[];

    const renderAttachments=()=>{
      list.replaceChildren();
      imageUrls.forEach(url=>URL.revokeObjectURL(url));
      imageUrls=[];

      for(const file of input.files){
        if(input.name==='photo'){
          const image=document.createElement('img');
          const url=URL.createObjectURL(file);
          imageUrls.push(url);
          image.alt='Selected candidate photo';
          image.addEventListener('error',()=>image.remove());
          image.src=url;
          list.append(image);
          continue;
        }
        const card=document.createElement('div');
        card.className='attachment-card';
        const filename=document.createElement('span');
        filename.textContent=file.name;
        card.append(filename);
        list.append(card);
      }
    };

    input.addEventListener('change',renderAttachments);
    input.form.addEventListener('reset',()=>setTimeout(renderAttachments,0));
    window.addEventListener('pageshow',renderAttachments);
    renderAttachments();
  });
  const enter=document.querySelector('.page-enter');
  const token=document.querySelector('meta[name="request-verification-token"]')?.content;
  const attachRequestToken=form=>{
    if(!token)return;
    const field=document.createElement('input');
    field.type='hidden';
    field.name='__RequestVerificationToken';
    field.value=token;
    form.appendChild(field);
    if(form.getAttribute('action')==='/admin/action'){
      form.action=adminAction;
      const electionField=document.createElement('input');
      electionField.type='hidden';
      electionField.name='activeElectionId';
      electionField.value=electionId;
      form.appendChild(electionField);
    }
  };
  document.querySelectorAll(`a[href="${electionPath}/logout"]`).forEach(link=>{
    link.addEventListener('click',event=>{
      event.preventDefault();
      event.stopPropagation();
      const form=document.createElement('form');
      form.method='post';
      form.action=link.href;
      attachRequestToken(form);
      document.body.appendChild(form);
      form.submit();
    });
  });
  document.querySelectorAll('.brand-mark').forEach(mark=>{
    mark.textContent='STI';
  });
  const votingNotice=document.querySelector('[data-voting-notice]');
  if(votingNotice){
    const closeButton=votingNotice.querySelector('[data-close-voting-notice]');
    const returnFocus=document.querySelector('.public-login-form input:not([type="hidden"])');
    document.body.appendChild(votingNotice);
    const close=()=>{votingNotice.remove();returnFocus?.focus();};
    closeButton?.addEventListener('click',close);
    votingNotice.addEventListener('click',event=>{if(event.target===votingNotice)close();});
    votingNotice.addEventListener('keydown',event=>{
      if(event.key==='Escape'){close();return;}
      if(event.key==='Tab'&&closeButton){event.preventDefault();closeButton.focus();}
    });
    closeButton?.focus();
  }
  if(pagePath==='/admin/settings'||pagePath==='/admin/new-election'){
    enter?.addEventListener('change',async event=>{
      const switcher=event.target.closest('[data-switch-election]');
      if(!switcher)return;

      const form=switcher.form;
      const main=switcher.closest('.admin-main');
      const status=form.querySelector('.settings-switch-status');
      const previousValue=Array.from(switcher.options).find(option=>option.defaultSelected)?.value;
      const url=new URL(form.action);
      url.searchParams.set(switcher.name,switcher.value);
      const panels=main.querySelectorAll('.settings-card-grid,.settings-delete-card');
      switcher.disabled=true;
      panels.forEach(panel=>{panel.inert=true;});
      status.hidden=false;
      status.textContent='Loading election…';

      try{
        const response=await fetch(url,{cache:'no-store'});
        if(!response.ok)throw new Error('Request failed');
        const nextPage=new DOMParser().parseFromString(await response.text(),'text/html');
        const nextMain=nextPage.querySelector('.admin-main');
        if(nextPage.querySelector('.public-login-form') && new URL(response.url).pathname.endsWith('/login')){
          status.textContent='Sign in again to switch elections.';
          return;
        }
        const nextSettings=nextMain?.querySelector('[data-settings-election]');
        if(nextSettings?.dataset.settingsElection!==switcher.value)throw new Error('Election unavailable');

        const scopedLinks='.sidebar a[href], .site-nav .brand, .site-footer a[href]';
        const links=document.querySelectorAll(scopedLinks);
        const nextLinks=nextPage.querySelectorAll(scopedLinks);
        if(links.length!==nextLinks.length)throw new Error('Navigation unavailable');
        history.replaceState(history.state,'',response.url);
        links.forEach((link,index)=>{
          link.setAttribute('href',nextLinks[index].getAttribute('href'));
        });
        main.replaceWith(nextMain);
        nextMain.querySelector('.voting-code-popup')?.showModal();
        nextMain.querySelector('[data-switch-election]')?.focus({preventScroll:true});
      }catch{
        status.textContent='Could not switch elections. Try again.';
      }finally{
        if(main.isConnected){
          switcher.value=previousValue;
          switcher.disabled=false;
          panels.forEach(panel=>{panel.inert=false;});
          switcher.focus({preventScroll:true});
        }
      }
    });
    const electionName=document.querySelector('#new-election input[name="type"]');
    if(electionName){
      const votingGroup=electionName.form.elements.namedItem('audience');
      const clubProgram=document.querySelector('#election-club-program');
      const startDate=electionName.form.elements.namedItem('start');
      const term=electionName.form.elements.namedItem('term');
      const updateTerm=()=>{
        if(!startDate.value){
          term.value=term.defaultValue;
          return;
        }
        const [year,month]=startDate.value.split('-').map(Number);
        const firstYear=month>=Number(term.dataset.schoolYearStartMonth)?year:year-1;
        term.value=`${String(firstYear).padStart(4,'0')}-${String(firstYear+1).padStart(4,'0')}`;
      };
      startDate.addEventListener('input',updateTerm);
      updateTerm();
      electionName.addEventListener('input',()=>{
        const name=electionName.value.trim().toLowerCase();
        const club=Array.from(electionName.list.options).find(option=>option.value.toLowerCase()===name);
        clubProgram.textContent=club?.label||'';
        clubProgram.hidden=!club;
        if(club) votingGroup.value=club.dataset.audience;
      });
    }
  }
  const roster=document.querySelector('.roster-workspace');
  if(roster){
    const filters=roster.querySelector('.roster-filter-form');
    const program=filters.elements.namedItem('program');
    const year=filters.elements.namedItem('year');
    const search=filters.elements.namedItem('query');
    const count=roster.querySelector('[data-roster-count]');
    const empty=roster.querySelector('[data-roster-empty]');
    const selectYear=roster.querySelector('[data-roster-select-year]');
    const selection=roster.querySelector('[data-roster-selection]');
    const selectedCount=roster.querySelector('[data-roster-selected-count]');
    const selectedCohorts=roster.querySelector('[data-roster-selected-cohorts]');
    const graduation=roster.querySelector('#roster-graduate');
    const selectedInput=graduation.querySelector('[name="selected"]');
    const formatCount=(n,noun)=>n.toLocaleString()+' '+noun+(n===1?'':'s');
    const sections=[...roster.querySelectorAll('[data-roster-program]')].map(section=>{
      const name=section.dataset.rosterProgram;
      const groups=[...section.querySelectorAll('[data-roster-year]')].map((body,index)=>{
        const label=body.dataset.yearLabel;
        const rows=[...body.querySelectorAll('[data-roster-row]')].map(element=>({
          element,
          name:element.querySelector('[data-student-name]').textContent,
          checkbox:element.querySelector('[data-roster-select]'),
          text:(name+' '+label+' '+element.textContent).toLowerCase()
        }));
        return {body,rows,open:index===0,label,year:body.dataset.rosterYear,
          toggle:body.querySelector('[data-toggle-roster-year]'),count:body.querySelector('[data-roster-year-count]')};
      });
      return {section,name,groups,all:section.querySelector('[data-roster-select-all]'),count:section.querySelector('[data-roster-program-count]')};
    });
    const groups=sections.flatMap(section=>section.groups.map(group=>({...group,program:section.name})));
    const rows=groups.flatMap(group=>group.rows);
    const readSelected=()=>groups.flatMap(group=>group.rows.filter(row=>row.checkbox?.checked)
      .map(row=>({id:row.checkbox.value,name:row.name,cohort:group.program+' · '+group.label})));
    const visibleChecks=section=>section.groups.flatMap(group=>group.rows)
      .filter(row=>!row.element.hidden && row.checkbox && !row.checkbox.disabled).map(row=>row.checkbox);
    const yearFourChecks=()=>groups.filter(group=>group.year==='4' && (!program.value||group.program===program.value))
      .flatMap(group=>group.rows).filter(row=>row.checkbox && !row.checkbox.disabled &&
        row.text.includes(search.value.trim().toLowerCase())).map(row=>row.checkbox);
    const updateSelection=()=>{
      const selected=readSelected();
      selection.hidden=selected.length===0;
      selectedCount.textContent=formatCount(selected.length,'student')+' selected';
      const cohorts=[...new Set(selected.map(student=>student.cohort))];
      selectedCohorts.textContent=cohorts.length===1?cohorts[0]:formatCount(cohorts.length,'program/year group');
      for(const section of sections){
        if(!section.all)continue;
        const checks=visibleChecks(section);
        const checked=checks.filter(check=>check.checked).length;
        section.all.disabled=checks.length===0;
        section.all.checked=checks.length>0 && checked===checks.length;
        section.all.indeterminate=checked>0 && checked<checks.length;
      }
      if(selectYear){
        const checks=yearFourChecks();
        selectYear.disabled=checks.length===0 || checks.every(check=>check.checked);
      }
    };
    const clearSelection=()=>{
      rows.forEach(row=>{if(row.checkbox)row.checkbox.checked=false;});
      updateSelection();
    };
    const render=(expand=false)=>{
      const query=search.value.trim().toLowerCase();
      let total=0;
      for(const section of sections){
        let sectionCount=0;
        for(const group of section.groups){
          const inScope=(!program.value||program.value===section.name) && (!year.value||year.value===group.year);
          const matching=inScope ? group.rows.filter(row=>row.text.includes(query)) : [];
          if(expand && matching.length && (year.value||query))group.open=true;
          const visible=new Set(group.open ? matching : []);
          group.rows.forEach(row=>{row.element.hidden=!visible.has(row);});
          group.body.hidden=matching.length===0;
          group.toggle.setAttribute('aria-expanded',String(group.open));
          group.count.textContent=formatCount(matching.length,'voter');
          sectionCount+=matching.length;
        }
        section.count.textContent=formatCount(sectionCount,'voter')+' · '+(year.selectedOptions[0]?.textContent||'All year levels');
        section.section.hidden=sectionCount===0;
        total+=sectionCount;
      }
      count.textContent=formatCount(total,'matching voter');
      empty.hidden=total!==0;
      updateSelection();
    };
    const updateFilters=()=>{
      clearSelection();
      const url=new URL(location.href);
      for(const field of [program,year,search]){
        if(field.value.trim())url.searchParams.set(field.name,field.value.trim());
        else url.searchParams.delete(field.name);
      }
      history.replaceState(history.state,'',url);
      render(true);
    };
    for(const section of sections){
      section.all?.addEventListener('change',()=>{
        visibleChecks(section).forEach(check=>{check.checked=section.all.checked;});
        updateSelection();
      });
      for(const group of section.groups){
        group.toggle.addEventListener('click',()=>{group.open=!group.open;render();});
      }
    }
    roster.addEventListener('change',event=>{
      if(event.target.matches('[data-roster-select]'))updateSelection();
    });
    filters.addEventListener('submit',event=>{event.preventDefault();updateFilters();});
    filters.addEventListener('reset',()=>setTimeout(updateFilters,0));
    program.addEventListener('change',updateFilters);
    year.addEventListener('change',updateFilters);
    search.addEventListener('input',updateFilters);
    roster.querySelector('[data-roster-clear-selection]').addEventListener('click',clearSelection);
    selectYear?.addEventListener('click',()=>{
      year.value='4';
      updateFilters();
      yearFourChecks().forEach(check=>{check.checked=true;});
      updateSelection();
    });
    roster.querySelectorAll('[data-open-roster-dialog]').forEach(button=>{
      const dialog=document.getElementById(button.dataset.openRosterDialog);
      button.addEventListener('click',()=>{
        if(dialog===graduation){
          const students=readSelected();
          if(!students.length)return;
          graduation.querySelector('h2').textContent='Mark '+formatCount(students.length,'student')+' as graduated?';
          graduation.querySelector('[data-roster-confirm-cohorts]').textContent=selectedCohorts.textContent+' · '+students.length.toLocaleString()+' selected';
          const review=graduation.querySelector('[data-roster-review]');
          review.replaceChildren(...students.map(student=>{
            const item=document.createElement('li');
            item.textContent=student.name+' ('+student.id+')';
            return item;
          }));
          selectedInput.value=JSON.stringify(students.map(student=>student.id));
        }
        dialog.showModal();
      });
    });
    roster.querySelectorAll('[data-close-roster-dialog]').forEach(button=>{
      button.addEventListener('click',()=>button.closest('dialog').close());
    });
    roster.querySelectorAll('[data-voter-action]').forEach(form=>{
      form.addEventListener('submit',event=>{
        if(event.defaultPrevented)return;
        for(const [name,value] of [['returnProgram',program.value],['returnYear',year.value],['returnQuery',search.value]]){
          let field=form.elements.namedItem(name);
          if(!field){
            field=document.createElement('input');
            field.type='hidden';
            field.name=name;
            form.appendChild(field);
          }
          field.value=value;
        }
        if(event.submitter)event.submitter.disabled=true;
      });
    });
    const params=new URLSearchParams(location.search);
    for(const field of [program,year]){
      const value=params.get(field.name);
      if([...field.options].some(option=>option.value===value))field.value=value;
    }
    search.value=(params.get('query')||'').slice(0,200);
    render(true);
  }

  document.querySelectorAll('.candidate-choices[data-max-selections]').forEach(group=>{
    const limit=Number(group.dataset.maxSelections);
    const choices=[...group.querySelectorAll('input[type="checkbox"]')];
    const note=group.querySelector('.selection-limit');
    choices.forEach(choice=>choice.addEventListener('change',()=>{
      const selected=choices.filter(item=>item.checked).length;
      if(selected>limit){
        choice.checked=false;
        if(note)note.textContent=`Choose up to ${limit} candidates.`;
        return;
      }
      if(note)note.textContent=selected===0?`Choose up to ${limit} candidates.`:`${selected} of ${limit} selected.`;
    }));
  });
  const archive=document.querySelector('[data-archive-list]');
  if(archive){
    const filters=archive.querySelector('[data-archive-filters]');
    if(filters){
      const term=filters.querySelector('[name="archive-term"]');
      const group=filters.querySelector('[name="archive-group"]');
      const rows=[...archive.querySelectorAll('[data-archive-row]')];
      const empty=archive.querySelector('[data-archive-empty]');
      const filterRows=()=>{
        for(const row of rows){
          row.hidden=Boolean((term.value&&row.dataset.term!==term.value)||(group.value&&row.dataset.group!==group.value));
        }
        empty.hidden=rows.some(row=>!row.hidden);
      };
      filters.addEventListener('change',filterRows);
      filters.hidden=false;
      filterRows();
    }
  }

  const ballotForm=document.querySelector(`form[action="${electionPath}/ballot"]`);
  if(ballotForm){
    const review=ballotForm.querySelector('[data-ballot-review]');
    if(review){
      review.removeAttribute('onclick');
      review.textContent='Review ballot';
      enableGuidedBallot(ballotForm);
    }
    let confirmed=false;
    ballotForm.addEventListener('submit',event=>{
      if(confirmed)return;
      event.preventDefault();
      const receipt=[...ballotForm.querySelectorAll('.position-card')].map(card=>{
        const position=card.querySelector('.position-head h2')?.textContent.trim()||'Position';
        const selected=[...card.querySelectorAll('.candidate-choices input:checked')]
          .map(input=>input.closest('.choice')?.querySelector('strong')?.textContent.trim()||'')
          .filter(Boolean);
        return {position,selections:selected.length?selected:['No selection']};
      });
      showBallotReceipt(receipt,()=>{
        confirmed=true;
        ballotForm.requestSubmit();
      },event.submitter??review);
    });
  }
  if(document.querySelector('.candidate-workspace')){
    const positionInput=document.querySelector('input[name="positionTitle"]');
    const candidateList=document.querySelector('#candidate-student-names');
    const candidateOptions=Array.from(candidateList.options);
    const positionChoices=Array.from(positionInput.list.options);
    const positionForm=document.querySelector('#position-form');
    const positionTitle=positionForm.elements.namedItem('title');
    const scopeField=positionForm.elements.namedItem('scope');
    const scopeOptions=Array.from(scopeField.options);
    const allowedScopes=new Set(scopeOptions.map(option=>option.value));
    const representativeTitles=new Map(Object.entries(JSON.parse(positionTitle.dataset.representatives))
      .map(([title,program])=>[title.toLowerCase(),program]));
    const representativeScopes=positionTitle.dataset.representativeScopes.split(',');
    const representativeTitle=title=>/\b(?:representative|rep)\b/i.test(title);
    const representativeGrade=title=>representativeTitle(title)
      ? title.match(/\b(?:grade|gr\.?)\s*(7|8|9|10|11|12)\b/i)?.[1]
      : undefined;
    const namedScopes=title=>{
      if(!representativeTitle(title))return [];
      const grade=representativeGrade(title);
      const named=representativeTitles.get(title.toLowerCase());
      const scopes=representativeScopes.filter(scope=>
        new RegExp(`\\b${scope==='MAWD'?'(?:IT)?MAWD':scope}\\b`,'i').test(title));
      return [...(grade?[`GRADE ${grade}`]:[]),...(named?[named]:[]),...scopes];
    };
    const positionError=scopes=>scopes.some(scope=>!allowedScopes.has(scope))
      ? 'Choose a representative from the programs or strands allowed for this election.'
      : '';
    const filterCandidateOptions=()=>{
      const title=positionInput.value.trim();
      const scopes=namedScopes(title);
      const error=positionError(scopes);
      positionInput.setCustomValidity(error);
      const selected=positionChoices.find(option=>option.value.toLowerCase()===title.toLowerCase());
      let {division,program,year}=selected?.dataset||{};
      if(!selected && representativeTitle(title)){
        year=representativeGrade(title);
        program=scopes.find(scope=>scope!=='JHS'&&scope!=='SHS'&&!scope.startsWith('GRADE '));
        division=year ? (Number(year)<=10?'JHS':'SHS') :
          program ? (program.startsWith('BS')?'COLLEGE':'SHS') : scopes.find(scope=>scope==='JHS'||scope==='SHS');
      }
      const matches=error?[]:candidateOptions.filter(({dataset:student})=>
        (!division || (division==='SCHOOL' ? ['JHS','SHS'].includes(student.division) : student.division===division)) &&
        (!program || student.program===program || (program==='BSBA' && student.program==='BSBAOM')) &&
        (!year || student.year===year));
      candidateList.replaceChildren(...matches);
    };
    positionInput.addEventListener('input',filterCandidateOptions);
    const nominationPanel=document.querySelector('#candidate-nomination');
    const positionEditor=document.querySelector('#positions');
    const closePositionEditor=positionEditor.querySelector('[data-close-position-editor]');
    const backToEditor=nominationPanel.querySelector('[data-return-to-position-editor]');
    const sidebar=document.querySelector('#candidate-workspace-sidebar');
    const toggleEditor=document.querySelector('[data-toggle-candidate-editor]');
    const setSidebarVisible=visible=>{
      sidebar.hidden=!visible;
      toggleEditor.textContent=visible?'Hide position editor':'Position editor';
      toggleEditor.setAttribute('aria-expanded',String(visible));
    };
    const showEditor=view=>{
      setSidebarVisible(true);
      nominationPanel.hidden=view==='positions';
      positionEditor.hidden=view!=='positions';
    };
    toggleEditor.hidden=false;
    toggleEditor.addEventListener('click',()=>{
      if(sidebar.hidden)showEditor('positions');
      else setSidebarVisible(false);
    });
    backToEditor.hidden=false;
    backToEditor.addEventListener('click',()=>{
      showEditor('positions');
      positionForm.elements.namedItem('title').focus();
    });
    setSidebarVisible(false);
    const openNomination=title=>{
      showEditor('candidate-nomination');
      if(title)positionInput.value=title;
      positionInput.readOnly=Boolean(title);
      filterCandidateOptions();
      const nameInput=positionInput.form.elements.namedItem('name');
      nameInput.focus();
      nameInput.scrollIntoView({block:'center'});
    };
    let editPosition=()=>{};
    if(positionForm){
      const positionId=positionForm.elements.namedItem('id');
      const yearField=positionForm.elements.namedItem('yearLevel');
      const syncRepresentativeScope=()=>{
        const title=positionTitle.value.trim();
        const grade=representativeGrade(title);
        const scopes=namedScopes(title);
        const program=scopes.find(scope=>scope!=='JHS'&&scope!=='SHS');
        const error=positionError(scopes);
        positionTitle.setCustomValidity(error);
        const fixed=!error && Boolean(program);
        if(fixed)scopeField.value=program;
        scopeField.disabled=fixed;
        if(grade && fixed)yearField.value=grade;
        else if(yearField.disabled)yearField.value='';
        yearField.disabled=Boolean(grade && fixed);
      };
      const positionOptions=Array.from(positionTitle.list.options);
      const picker=positionTitle.closest('.position-picker');
      const pickerToggle=picker?.querySelector('.position-picker-toggle');
      const pickerList=picker?.querySelector('.position-picker-list');
      const showPositions=visible=>{
        if(!pickerList)return;
        pickerList.hidden=!visible;
        pickerToggle.setAttribute('aria-expanded',String(visible));
      };
      const findPosition=title=>positionOptions.find(option=>option.value.toLowerCase()===title.trim().toLowerCase());
      const selectedPosition=()=>positionId.value ? positionOptions.find(option=>option.dataset.id===positionId.value) : undefined;
      const voterCount=positionForm.querySelector('.position-electorate');
      const candidateSummary=document.querySelector('.position-editor-candidates');
      const removePosition=document.querySelector('#position-delete');
      let previewTimer;
      let previewRequest;
      const cancelPreview=()=>{
        clearTimeout(previewTimer);
        previewRequest?.abort();
      };
      const previewElectorate=()=>{
        cancelPreview();
        if(positionTitle.validity.customError){
          voterCount.hidden=false;
          voterCount.textContent=positionTitle.validationMessage;
          return;
        }
        voterCount.hidden=false;
        voterCount.textContent='Counting eligible voters…';
        previewTimer=setTimeout(async()=>{
          const request=new AbortController();
          previewRequest=request;
          const query=new URLSearchParams({
            electionId:positionForm.dataset.electionId,
            title:positionTitle.value.trim(),
            scope:scopeField.value,
            yearLevel:yearField.value
          });
          try {
            const response=await fetch(`${electionPath}/admin/position-electorate?${query}`,{signal:request.signal});
            if(!response.ok)throw new Error('Could not count eligible voters.');
            const {count}=await response.json();
            if(!request.signal.aborted)
              voterCount.textContent=`${count.toLocaleString()} eligible ${count===1?'voter':'voters'} if saved`;
          } catch {
            if(!request.signal.aborted) voterCount.textContent='Could not count eligible voters. Change a field to retry.';
          }
        },200);
      };
      const refreshPosition=selected=>{
        cancelPreview();
        const exists=Boolean(selected?.dataset.id);
        positionId.value=selected?.dataset.id||'';
        positionTitle.value=selected?.value||'';
        yearField.disabled=false;
        yearField.value=selected?.dataset.year||'';
        positionForm.elements.namedItem('maxSelections').value=selected?.dataset.limit||'1';
        const scope=selected?.dataset.scope;
        scopeField.value=allowedScopes.has(scope)?scope:scopeOptions[0].value;
        syncRepresentativeScope();
        voterCount.hidden=!exists;
        if(exists) voterCount.textContent=`${Number(selected.dataset.voters).toLocaleString()} eligible voters for the saved position`;
        candidateSummary.hidden=!exists||selected.disabled;
        const candidates=Number(selected?.dataset.candidates||0);
        candidateSummary.querySelector('.position-candidate-count').textContent=`${candidates} ${candidates===1?'candidate':'candidates'}`;
        removePosition.hidden=!exists||selected.dataset.onBallot!=='true'||candidates>0;
        removePosition.elements.namedItem('id').value=positionId.value;
      };
      editPosition=title=>{
        const option=findPosition(title);
        if(!option)return;
        showEditor('positions');
        refreshPosition(option);
        positionTitle.focus();
      };
      positionTitle.addEventListener('input',()=>{
        syncRepresentativeScope();
        previewElectorate();
      });
      scopeField.addEventListener('change',previewElectorate);
      yearField.addEventListener('change',previewElectorate);
      positionTitle.addEventListener('change',()=>{
        const option=findPosition(positionTitle.value);
        if(option && !option.disabled && option.dataset.id!==positionId.value){
          refreshPosition(option);
          if(!option.dataset.id)previewElectorate();
        }
      });
      const availablePositions=positionOptions.filter(option=>!option.disabled);
      if(pickerList && availablePositions.length){
        positionTitle.removeAttribute('list');
        pickerToggle.hidden=false;
        availablePositions.forEach(option=>{
          const choice=document.createElement('button');
          choice.type='button';
          choice.textContent=option.value;
          choice.addEventListener('click',()=>{
            refreshPosition(option);
            if(!option.dataset.id)previewElectorate();
            showPositions(false);
            positionTitle.focus();
          });
          pickerList.appendChild(choice);
        });
        pickerToggle.addEventListener('click',()=>showPositions(pickerList.hidden));
        picker.addEventListener('keydown',event=>{
          if(event.key!=='Escape'||pickerList.hidden)return;
          showPositions(false);
          pickerToggle.focus();
        });
        document.addEventListener('click',event=>{
          if(!picker.contains(event.target))showPositions(false);
        });
      }
      const newPosition=positionForm.querySelector('[data-new-position]');
      newPosition.hidden=false;
      newPosition.addEventListener('click',()=>{
        showPositions(false);
        refreshPosition();
        previewElectorate();
        positionTitle.focus();
      });
      closePositionEditor.hidden=false;
      closePositionEditor.addEventListener('click',()=>refreshPosition(selectedPosition()));
      candidateSummary.querySelector('[data-nominate]').addEventListener('click',()=>openNomination(selectedPosition()?.value));
      refreshPosition(selectedPosition());
      toggleEditor.addEventListener('click',()=>{
        if(!sidebar.hidden && voterCount.hidden)previewElectorate();
      });
    }
    document.querySelectorAll('[data-nominate-position]').forEach(button=>
      button.addEventListener('click',()=>openNomination(button.dataset.nominatePosition)));
    document.querySelectorAll('[data-edit-ballot-position]').forEach(button=>
      button.addEventListener('click',()=>editPosition(button.dataset.editBallotPosition)));
    const candidateScrollKey=electionPath+'candidate-list-scroll-position';
    const candidatePositionKey=electionPath+'candidate-list-position';
    const savedScroll=Number(sessionStorage.getItem(candidateScrollKey));
    const savedPosition=sessionStorage.getItem(candidatePositionKey);
    sessionStorage.removeItem(candidateScrollKey);
    sessionStorage.removeItem(candidatePositionKey);
    const restoreCandidatePosition=()=>{
      const panel=[...document.querySelectorAll('[data-ballot-position]')].find(item=>item.dataset.ballotPosition===savedPosition);
      const top=Number.isFinite(savedScroll)&&savedScroll>0?savedScroll:panel?panel.getBoundingClientRect().top+window.scrollY:null;
      if(top===null)return;
      const root=document.documentElement;
      const previousBehavior=root.style.scrollBehavior;
      root.style.scrollBehavior='auto';
      window.scrollTo(0,top);
      requestAnimationFrame(()=>{root.style.scrollBehavior=previousBehavior;});
    };
    if((savedPosition||savedScroll>0))setTimeout(restoreCandidatePosition,80);
    const positionOrder=[...(positionInput?.list?.options||[])].map(option=>option.value);
    if(positionInput){
      const lastPositionKey=electionPath+'candidate-last-position-title';
      const savedTitle=localStorage.getItem(lastPositionKey);
      if(positionOrder.includes(savedTitle))positionInput.value=savedTitle;
      filterCandidateOptions();
      positionInput.form.addEventListener('submit',()=>localStorage.setItem(lastPositionKey,positionInput.value.trim()));
    }
    const table=document.querySelector('.candidate-source-table tbody');
    if(table){
      const tableCard=table.closest('.table-card');
      const groups=new Map();
      Array.from(table.rows).forEach(row=>{const title=row.dataset.position;if(!groups.has(title))groups.set(title,[]);groups.get(title).push(row);});
      document.querySelectorAll('[data-ballot-position]').forEach(positionRow=>{
        const title=positionRow.dataset.ballotPosition;
        const candidateRows=groups.get(title);
        if(!candidateRows)return;
        const panel=document.createElement('section');
        panel.className='candidate-position-panel ballot-position-candidates';
        panel.setAttribute('aria-label',`Candidates for ${title}`);
        panel.innerHTML=`
          <div class="candidate-position-actions">
            <form method="post" action="/admin/action" class="remove-position-candidates">
              <input type="hidden" name="action" value="candidate-remove-all">
              <input type="hidden" name="position" value="${escapeHtml(title)}">
              <button class="button button-outline" type="submit">Remove all candidates</button>
            </form>
          </div>
          <div class="table-card"><table><thead>${tableCard.querySelector('thead').innerHTML}</thead><tbody></tbody></table></div>`;
        const panelBody=panel.querySelector('tbody');
        candidateRows.forEach(row=>panelBody.appendChild(row));
        const removeForm=panel.querySelector('form');
        attachRequestToken(removeForm);
        removeForm.addEventListener('submit',event=>{
          if(!confirm(`Remove all candidates from ${title}? The ${candidateRows.length} candidate(s) in this position will be permanently deleted. The position itself will remain.`)){event.preventDefault();return;}
          sessionStorage.setItem(candidateScrollKey,String(window.scrollY));
          sessionStorage.setItem(candidatePositionKey,title);
        });
        positionRow.appendChild(panel);
      });
      tableCard.hidden=table.rows.length===0;
      document.querySelectorAll(`form[action="${adminAction}"]`).forEach(form=>{
        const action=form.querySelector('input[name="action"]')?.value;
        if(!['candidate-photo','candidate-photo-remove','candidate-delete','candidate-party-assign'].includes(action))return;
        if(action==='candidate-party-assign'){
          const select=form.elements.namedItem('partyName');
          const status=form.querySelector('[role="status"]');
          let savedParty=select.value;
          select.addEventListener('change',()=>form.requestSubmit());
          form.addEventListener('submit',async event=>{
            event.preventDefault();
            const data=new FormData(form);
            select.disabled=true;
            status.textContent='';
            try {
              const response=await fetch(form.getAttribute('action'),{method:'POST',headers:{Accept:'application/json'},body:data});
              if(response.redirected || response.status===401)throw new Error('Your session expired. Sign in again to save the party.');
              if(!response.headers.get('content-type')?.includes('application/json'))
                throw new Error(response.status===400?'This form expired. Reopen Candidates and try again.':'Could not save the party.');
              const result=await response.json();
              if(!response.ok)throw new Error(result.message||'Could not save the party.');
              savedParty=result.party;
              const counts=new Map(Object.entries(result.counts).map(([name,count])=>[name.toLowerCase(),count]));
              document.querySelectorAll('.party-candidate-count[data-party]').forEach(count=>{
                count.textContent=String(counts.get(count.dataset.party.toLowerCase())||0);
              });
            } catch(error) {
              select.value=savedParty;
              status.textContent=error instanceof SyntaxError?'Could not read the party save response.':error.message;
            } finally {
              select.disabled=false;
            }
          });
          return;
        }
        const photoInput=form.querySelector('input[type="file"]');
        photoInput?.addEventListener('change',()=>{
          if(photoInput.files.length)form.requestSubmit();
        });
        form.addEventListener('submit',()=>{
          const panel=form.closest('[data-ballot-position]');
          sessionStorage.setItem(candidateScrollKey,String(window.scrollY));
          if(panel)sessionStorage.setItem(candidatePositionKey,panel.dataset.ballotPosition);
        });
      });
    }
  }
  if(enter) enter.addEventListener('click',e=>{const a=e.target.closest('a[href]');if(!a||a.origin!==location.origin||a.target||e.metaKey||e.ctrlKey||a.closest('.option-three-workspace .sidebar nav'))return;const to=a.getAttribute('href');if(!to||to.startsWith('/logout'))return;e.preventDefault();enter.classList.add('leaving');setTimeout(()=>location.href=to,110)});
});

function escapeHtml(value){return value.replace(/[&<>'"]/g,char=>({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[char]));}

function enableGuidedBallot(form){
  const cards=[...form.querySelectorAll('.position-card')];
  const steps=[...form.querySelectorAll('[data-ballot-step]')];
  const previous=form.querySelector('[data-ballot-previous]');
  const next=form.querySelector('[data-ballot-next]');
  const progress=form.closest('.guided-ballot').querySelector('[data-ballot-progress]');
  const progressBar=progress.querySelector('progress');
  const progressLabel=progress.querySelector('#ballot-progress-label');
  const clearButtons=cards.map(card=>card.querySelector('[data-ballot-clear]'));
  let current=0;

  const updateProgress=()=>{
    const answered=cards.map(card=>Boolean(card.querySelector('.candidate-choices input:checked')));
    const count=answered.filter(Boolean).length;
    progressBar.value=count;
    progressLabel.textContent=`${count} of ${cards.length} positions answered`;
    steps.forEach((step,index)=>{
      const marker=step.querySelector('[data-ballot-answered]');
      marker.textContent=answered[index]?'✓':'';
      marker.setAttribute('aria-label',answered[index]?'Answered':'Unanswered');
      clearButtons[index].hidden=!answered[index];
    });
  };
  const showPosition=(index,focus=false)=>{
    current=index;
    cards.forEach((card,i)=>{
      card.hidden=i!==index;
      if(i===index)steps[i].setAttribute('aria-current','step');
      else steps[i].removeAttribute('aria-current');
    });
    previous.disabled=index===0;
    next.disabled=index===cards.length-1;
    if(focus)cards[index].querySelector('h2').focus();
  };
  steps.forEach((step,index)=>step.addEventListener('click',()=>showPosition(index,true)));
  previous.addEventListener('click',()=>showPosition(current-1,true));
  next.addEventListener('click',()=>showPosition(current+1,true));
  clearButtons.forEach((button,index)=>button.addEventListener('click',()=>{
    for(const input of cards[index].querySelectorAll('.candidate-choices input:checked')){
      input.checked=false;
      input.dispatchEvent(new Event('change',{bubbles:true}));
    }
    cards[index].querySelector('h2').focus();
  }));
  form.addEventListener('change',updateProgress);
  window.addEventListener('pageshow',updateProgress);
  form.classList.add('guided-ballot-active');
  form.querySelector('[data-ballot-navigation]').hidden=false;
  progress.hidden=false;
  previous.hidden=false;
  next.hidden=false;
  showPosition(0);
  updateProgress();
}

function showBallotReceipt(positions,onConfirm,trigger=document.activeElement){
  const overlay=document.createElement('div');
  overlay.className='ballot-receipt-overlay';
  const dialog=document.createElement('section');
  dialog.className='ballot-receipt';
  dialog.setAttribute('role','dialog');
  dialog.setAttribute('aria-modal','true');
  dialog.setAttribute('aria-labelledby','ballot-receipt-title');
  dialog.tabIndex=-1;

  const header=document.createElement('header');
  header.className='ballot-receipt-header';
  header.innerHTML='<span class="eyebrow">VOTING RECEIPT</span><h2 id="ballot-receipt-title">Review your selections</h2><p>Please check each position before casting your ballot.</p>';
  dialog.appendChild(header);

  const list=document.createElement('div');
  list.className='ballot-receipt-list';
  positions.forEach(item=>{
    const row=document.createElement('article');
    row.className='ballot-receipt-item';
    const title=document.createElement('h3');
    title.textContent=item.position;
    const selections=document.createElement('ul');
    item.selections.forEach(name=>{
      const selection=document.createElement('li');
      selection.textContent=name;
      selections.appendChild(selection);
    });
    row.append(title,selections);
    list.appendChild(row);
  });
  dialog.appendChild(list);

  const footer=document.createElement('footer');
  footer.className='ballot-receipt-footer';
  const note=document.createElement('p');
  note.textContent='Once confirmed, your ballot cannot be changed.';
  const actions=document.createElement('div');
  actions.className='ballot-receipt-actions';
  const back=document.createElement('button');
  back.type='button';
  back.className='button button-outline';
  back.textContent='Back to ballot';
  const confirm=document.createElement('button');
  confirm.type='button';
  confirm.className='button button-dark';
  confirm.textContent='Confirm and cast vote';
  actions.append(back,confirm);
  footer.append(note,actions);
  dialog.appendChild(footer);
  overlay.appendChild(dialog);
  document.body.appendChild(overlay);

  const close=()=>{
    overlay.remove();
    trigger?.focus();
  };
  back.addEventListener('click',close);
  overlay.addEventListener('click',event=>{if(event.target===overlay)close();});
  dialog.addEventListener('keydown',event=>{
    if(event.key==='Escape'){close();return;}
    if(event.key==='Tab'){
      const focusable=[back,confirm];
      const current=focusable.indexOf(document.activeElement);
      if(event.shiftKey&&current===0){event.preventDefault();confirm.focus();}
      else if(!event.shiftKey&&current===focusable.length-1){event.preventDefault();back.focus();}
    }
  });
  confirm.addEventListener('click',()=>{
    confirm.disabled=true;
    confirm.textContent='Submitting ballot…';
    onConfirm();
  });
  back.focus();
}
